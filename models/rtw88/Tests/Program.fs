module FakeRtw88.Tests.Program

open System
open System.IO
open System.Collections.Generic
open FakeRtw88

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) (detail: string) =
    if cond then
        passed <- passed + 1
        printfn "PASS %s" name
    else
        failed <- failed + 1
        eprintfn "FAIL %s: %s" name detail

let checkEq<'T when 'T : equality> (name: string) (actual: 'T) (expected: 'T) =
    check name (actual = expected) $"expected {expected}, got {actual}"

/// Simple guest-physical RAM backing store implementing IRtw88Dma.
type TestHostMem(size: int) =
    let ram = Array.zeroCreate<byte> size
    let irqTransitions = List<bool>()
    let mutable irqLine = false

    member _.Ram = ram
    member _.IrqLine = irqLine
    member _.IrqTransitions = irqTransitions
    member _.ClearTransitions() = irqTransitions.Clear()

    interface IRtw88Dma with
        member _.ReadPhys(addr, dst, offset, len) =
            if addr + uint64 len > uint64 ram.Length then false
            else
                Array.blit ram (int addr) dst offset len
                true
        member _.WritePhys(addr, src, offset, len) =
            if addr + uint64 len > uint64 ram.Length then false
            else
                Array.blit src offset ram (int addr) len
                true
        member _.RaiseIrq(asserted) =
            irqLine <- asserted
            irqTransitions.Add asserted

let private makeDriver (mem: TestHostMem) (dev: Rtw88Device) : Rtw88.Rtw88State * Rtw88.Rtw88PciOps =
    let bus : Rtw88.Rtw88Bus = {
        Read8 = fun off -> dev.MmioRead8 off
        Read16 = fun off -> dev.MmioRead16 off
        Read32 = fun off -> dev.MmioRead32 off
        Write8 = fun off v -> dev.MmioWrite8(off, v)
        Write16 = fun off v -> dev.MmioWrite16(off, v)
        Write32 = fun off v -> dev.MmioWrite32(off, v)
    }
    let dma : Rtw88.Rtw88DmaOps = {
        ReadMem = fun a dst off len -> (mem :> IRtw88Dma).ReadPhys(a, dst, off, len)
        WriteMem = fun a src off len -> (mem :> IRtw88Dma).WritePhys(a, src, off, len)
        Wmb = fun () -> System.Threading.Thread.MemoryBarrier()
        Rmb = fun () -> System.Threading.Thread.MemoryBarrier()
    }
    let pci : Rtw88.Rtw88PciOps = {
        Read16 = fun off -> uint16 (dev.Pci.Read(off, 2))
        Write16 = fun off v -> dev.Pci.Write(off, 2, uint32 v)
        Read32 = fun off -> dev.Pci.Read(off, 4)
    }
    Rtw88.createState bus dma, pci

/// Builds a synthetic RTL8822B firmware binary with valid 64B header + 16-bit XOR checksums.
let private buildSyntheticFw (dmemLen: int) (imemLen: int) : byte[] =
    let dmemTotal = dmemLen + 8
    let imemTotal = imemLen + 8
    let fw = Array.zeroCreate<byte> (64 + dmemTotal + imemTotal)
    Le.put16 fw 0 0x8822 // signature
    Le.put16 fw 4 30     // version 30
    fw.[6] <- 20uy       // subversion 20
    fw.[7] <- 0uy        // subindex 0
    fw.[0x18] <- 0x08uy  // mem_usage (no EMEM)
    Le.put16 fw 0x1C 14  // H2C version 14
    Le.put32 fw 0x20 0x80200000u
    Le.put32 fw 0x24 (uint32 dmemLen)
    Le.put32 fw 0x30 (uint32 imemLen)
    Le.put32 fw 0x3C 0x80000000u
    let fillSection (startOff: int) (bodyLen: int) (seed: int) =
        let mutable xorAcc = 0us
        for i in 0 .. bodyLen - 1 do
            fw.[startOff + i] <- byte ((i * 13 + seed) &&& 0xFF)
        let mutable i = 0
        while i + 1 < bodyLen do
            xorAcc <- xorAcc ^^^ uint16 (Le.u16 fw (startOff + i))
            i <- i + 2
        // Store 16-bit XOR complement in trailer so total 16-bit XOR across section == 0
        Le.put16 fw (startOff + bodyLen) (int xorAcc)
    fillSection 64 dmemLen 0x37
    fillSection (64 + dmemTotal) imemLen 0xA5
    fw

let private setupAllRings (st: Rtw88.Rtw88State) =
    let mutable descCursor = 0x01000UL
    let mutable bufCursor = 0x10000UL
    for q in 0 .. Rtw88.TXQ_COUNT - 1 do
        let len = if q = Rtw88.TXQ_BCN then 1 else 8
        let slotSz = if q = Rtw88.TXQ_BCN then 4224 else 2048
        match Rtw88.initTxRing st q descCursor bufCursor slotSz len with
        | Rtw88.Rtw88Ok () -> ()
        | Rtw88.Rtw88Err e -> failwith $"initTxRing q={q} failed: {e}"
        descCursor <- descCursor + 0x400UL
        bufCursor <- bufCursor + uint64 (len * slotSz)
    match Rtw88.initRxRing st descCursor bufCursor 2048 16 with
    | Rtw88.Rtw88Ok () -> ()
    | Rtw88.Rtw88Err e -> failwith $"initRxRing failed: {e}"
    Rtw88.setupPciDma st

let private makeBeaconFrame (bssid: byte[]) (ssid: string) (ch: int) : byte[] =
    let sb = System.Text.Encoding.ASCII.GetBytes(ssid)
    let f = Array.zeroCreate<byte> (36 + 2 + sb.Length + 3)
    Le.put16 f 0 0x0080
    for i in 0 .. 5 do f.[4 + i] <- 0xFFuy
    Array.blit bssid 0 f 10 6
    Array.blit bssid 0 f 16 6
    Le.put16 f 32 100
    Le.put16 f 34 0x0411
    f.[36] <- 0uy
    f.[37] <- byte sb.Length
    Array.blit sb 0 f 38 sb.Length
    f.[38 + sb.Length] <- 3uy
    f.[39 + sb.Length] <- 1uy
    f.[40 + sb.Length] <- byte ch
    f

// ---------------------------------------------------------------------------
// 1. PCI probe & BAR2 sizing (10ec:b822)
// ---------------------------------------------------------------------------
let testPciProbe () =
    let mem = TestHostMem(0x200000)
    let dev = Rtw88Device(mem)
    let _, pci = makeDriver mem dev
    checkEq "pci: vendor+device 10ec:b822" (dev.Pci.Read(0x00, 4)) 0xB82210ECu
    checkEq "pci: class 0x028000" (dev.Pci.Read(0x08, 4) >>> 8) 0x028000u
    // BAR2 64-bit 64 KiB sizing
    dev.Pci.Write(0x18, 4, 0xFFFFFFFFu)
    dev.Pci.Write(0x1C, 4, 0xFFFFFFFFu)
    checkEq "pci: BAR2 64 KiB 64-bit mask" (dev.Pci.Read(0x18, 4)) 0xFFFF0004u
    dev.Pci.Write(0x18, 4, 0xA4300000u)
    dev.Pci.Write(0x1C, 4, 0u)
    checkEq "pci: BAR2 assigned 0xA4300000" dev.Pci.Bar2Address 0xA4300000UL
    match Rtw88.probePci pci with
    | Rtw88.Rtw88Ok cmd ->
        check "pci: probePci enables MEM+BusMaster" ((cmd &&& 0x0006us) = 0x0006us) $"cmd=0x{cmd:x}"
    | Rtw88.Rtw88Err e -> check "pci: probePci ok" false $"{e}"

// ---------------------------------------------------------------------------
// 2. Power-on / Power-off state machine
// ---------------------------------------------------------------------------
let testPowerSequence () =
    let mem = TestHostMem(0x200000)
    let dev = Rtw88Device(mem)
    let st, pci = makeDriver mem dev
    Rtw88.probePci pci |> ignore
    check "pwr: starts powered off (REG_CR=0xEA)" (not dev.PoweredOn && dev.MmioRead8 0x0100u = 0xEAuy) "bad reset power state"
    match Rtw88.powerOn st with
    | Rtw88.Rtw88Ok () ->
        check "pwr: powerOn transitions device to active" (dev.PoweredOn && st.PoweredOn && st.Is2T2R && st.CutVersion = 2) "powerOn state mismatch"
    | Rtw88.Rtw88Err e -> check "pwr: powerOn ok" false $"{e}"
    // Re-running powerOn cycles off->on cleanly
    match Rtw88.powerOn st with
    | Rtw88.Rtw88Ok () -> check "pwr: idempotent powerOn cycle succeeds" dev.PoweredOn "not powered on"
    | Rtw88.Rtw88Err e -> check "pwr: idempotent powerOn cycle" false $"{e}"
    match Rtw88.powerOff st with
    | Rtw88.Rtw88Ok () -> check "pwr: powerOff sets REG_CR=0xEA" (not dev.PoweredOn && dev.MmioRead8 0x0100u = 0xEAuy) "not powered off"
    | Rtw88.Rtw88Err e -> check "pwr: powerOff ok" false $"{e}"

// ---------------------------------------------------------------------------
// 3. eFuse physical read, logical decode & MAC/RFE/board/TX-power extraction
// ---------------------------------------------------------------------------
let testEfuse () =
    let mem = TestHostMem(0x200000)
    let dev = Rtw88Device(mem)
    let customMac = [| 0x02uy; 0x10uy; 0xECuy; 0xB8uy; 0x22uy; 0x99uy |]
    dev.SetMacAddress customMac
    let st, pci = makeDriver mem dev
    Rtw88.probePci pci |> ignore
    Rtw88.powerOn st |> ignore
    match Rtw88.readEfuseInfo st with
    | Rtw88.Rtw88Ok info ->
        checkEq "efuse: MAC matches programmed OTP" info.MacAddr customMac
        checkEq "efuse: RFE option = 2" info.RfeOption 2uy
        checkEq "efuse: channel plan = 0x7F" info.ChannelPlan 0x7Fuy
        checkEq "efuse: country = US" (char info.CountryCode0, char info.CountryCode1) ('U', 'S')
        checkEq "efuse: 2x2 TX power indices" (info.TxPwrIdx2gA, info.TxPwrIdx2gB, info.TxPwrIdx5gA, info.TxPwrIdx5gB) (0x28uy, 0x28uy, 0x28uy, 0x28uy)
    | Rtw88.Rtw88Err e -> check "efuse: readEfuseInfo ok" false $"{e}"

// ---------------------------------------------------------------------------
// 4. Real evans rtw8822b_fw.bin download + checksum verification + corruption reject
// ---------------------------------------------------------------------------
let testFirmwareDownload () =
    let mem = TestHostMem(0x200000)
    let dev = Rtw88Device(mem)
    let st, pci = makeDriver mem dev
    Rtw88.probePci pci |> ignore
    setupAllRings st
    Rtw88.powerOn st |> ignore

    // Test against real evans firmware if present, plus synthetic firmware
    let realFwPath = "/srv/rbt/dev/evans-rtw88/firmware/rtw8822b_fw.bin"
    let fwBytes, isReal =
        if File.Exists realFwPath then File.ReadAllBytes realFwPath, true
        else buildSyntheticFw 5120 12288, false

    // Request HW feature report before FW boot (exact Linux probe sequence)
    dev.MmioWrite8(Rtw88.REG_C2HEVT, Rtw88.C2H_HW_FEATURE_DUMP)
    match Rtw88.downloadFirmware st fwBytes with
    | Rtw88.Rtw88Ok hdr ->
        checkEq "fw: signature 0x8822" hdr.Signature 0x8822us
        checkEq "fw: version 30.20" (hdr.Version, hdr.Subversion) (30us, 20uy)
        checkEq "fw: H2C version 14" hdr.H2cFmtVer 14us
        check "fw: device reports FW_READY" (dev.FwReady && st.FwLoaded && not dev.DdmaChecksumFailed) $"fwReady={dev.FwReady}"
        checkEq "fw: DMEM bytes uploaded" dev.FwDmemBytes (hdr.DmemSize + 8)
        checkEq "fw: IMEM bytes uploaded" dev.FwImemBytes (hdr.ImemSize + 8)
        checkEq "fw: zero TXD checksum errors" dev.TxChecksumErrors 0
        if isReal then
            checkEq "fw: real evans rtw8822b_fw.bin exact size 161240" fwBytes.Length 161240
        match Rtw88.readHwFeatureReport st.Bus with
        | Some feat -> checkEq "fw: HW feature report returned (10B)" feat.Length 10
        | None -> check "fw: HW feature report present" false "missing C2H_HW_FEATURE_REPORT"
    | Rtw88.Rtw88Err e ->
        check "fw: downloadFirmware ok" false $"{e}"

    // Corrupt a byte in IMEM and verify DDMA hardware checksum rejects it!
    let badFw = Array.copy fwBytes
    badFw.[badFw.Length - 20] <- badFw.[badFw.Length - 20] ^^^ 0x55uy
    match Rtw88.downloadFirmware st badFw with
    | Rtw88.Rtw88Err Rtw88.ErrFwChecksumFail ->
        check "fw: corrupted IMEM rejected by 16-bit XOR DDMA checksum" dev.DdmaChecksumFailed "expected checksum fail"
    | other ->
        check "fw: corrupted IMEM rejected" false $"got {other}"

// ---------------------------------------------------------------------------
// 5. MAC / LLT / Channel Tuning (2.4 GHz + 5 GHz 20/40/80 MHz) / Security CAM
// ---------------------------------------------------------------------------
let testMacLltChannelAndCam () =
    let mem = TestHostMem(0x200000)
    let dev = Rtw88Device(mem)
    let st, pci = makeDriver mem dev
    Rtw88.probePci pci |> ignore
    setupAllRings st
    Rtw88.powerOn st |> ignore
    Rtw88.downloadFirmware st (buildSyntheticFw 1024 2048) |> ignore

    match Rtw88.initMacAndLlt st with
    | Rtw88.Rtw88Ok () ->
        check "mac: Auto-LLT completed" dev.LltInitialized "LLT not initialized"
    | Rtw88.Rtw88Err e -> check "mac: initMacAndLlt ok" false $"{e}"

    let mac = [| 0x02uy; 0xE0uy; 0x4Cuy; 0x88uy; 0x22uy; 0xBEuy |]
    let bssid = [| 0x02uy; 0xAAuy; 0xBBuy; 0xCCuy; 0xDDuy; 0xEEuy |]
    checkEq "mac: setMacAddress" (Rtw88.setMacAddress st mac) (Rtw88.Rtw88Ok ())
    checkEq "mac: MACID reg programmed" (dev.ReadMacAddrReg()) mac
    checkEq "mac: setBssid" (Rtw88.setBssid st bssid) (Rtw88.Rtw88Ok ())
    checkEq "mac: BSSID reg programmed" (dev.ReadBssidReg()) bssid

    // 2.4 GHz ch 6 (20 MHz) and 5 GHz ch 36 (80 MHz)
    checkEq "rf: tune 2.4GHz ch 6 20MHz" (Rtw88.setChannel st 6 Rtw88.BW_20M Rtw88.SC_20_DONTCARE) (Rtw88.Rtw88Ok ())
    checkEq "rf: device tuned to ch 6 BW20" (dev.LastChannel, dev.LastBw) (6, Rtw88.BW_20M)
    checkEq "rf: tune 5GHz ch 36 80MHz" (Rtw88.setChannel st 36 Rtw88.BW_80M Rtw88.SC_20_LOWER) (Rtw88.Rtw88Ok ())
    checkEq "rf: device tuned to ch 36 BW80" (dev.LastChannel, dev.LastBw) (36, Rtw88.BW_80M)
    check "rf: invalid channel 99 rejected" (match Rtw88.setChannel st 99 Rtw88.BW_20M 0 with Rtw88.Rtw88Err _ -> true | _ -> false) "should reject ch 99"

    // Security CAM AES-128 PTK install
    Rtw88.enableSecEngine st true
    let ptk = Array.init 16 (fun i -> byte (0x10 + i))
    checkEq "sec: writeSecCamAesKey slot 4" (Rtw88.writeSecCamAesKey st 4 0 bssid ptk) (Rtw88.Rtw88Ok ())
    checkEq "sec: CAM key word 2 matches PTK[0..3]" (dev.ReadSecCamWord(4, 2)) 0x13121110u
    checkEq "sec: clearSecCamEntry slot 4" (Rtw88.clearSecCamEntry st 4) (Rtw88.Rtw88Ok ())
    checkEq "sec: CAM entry 4 cleared" (dev.ReadSecCamWord(4, 0)) 0u

// ---------------------------------------------------------------------------
// 6. H2C Mailbox v14, Scan Beacons, Virtual AP Probe/Auth/Assoc & Data TX/RX
// ---------------------------------------------------------------------------
let testScanAssocAndDataPath () =
    let mem = TestHostMem(0x200000)
    let dev = Rtw88Device(mem)
    let st, pci = makeDriver mem dev
    Rtw88.probePci pci |> ignore
    setupAllRings st
    Rtw88.powerOn st |> ignore
    Rtw88.downloadFirmware st (buildSyntheticFw 1024 2048) |> ignore
    Rtw88.initMacAndLlt st |> ignore
    Rtw88.enableInterrupts st Rtw88.IMR_DEFAULT_0 Rtw88.IMR_DEFAULT_1 Rtw88.IMR_DEFAULT_3

    let apBssid = [| 0x02uy; 0x88uy; 0x22uy; 0xBEuy; 0x55uy; 0x01uy |]
    let staMac = [| 0x02uy; 0xE0uy; 0x4Cuy; 0x88uy; 0x22uy; 0xBEuy |]
    dev.ConfigureVirtualAp(apBssid, "RBT-EVANS-5G", 36)
    dev.AddScanBeacon(makeBeaconFrame apBssid "RBT-EVANS-5G" 36)

    // H2C packet (GENERAL_INFO) over H2CQ + H2C mailbox scan notify
    match Rtw88.sendH2cPacket st Rtw88.H2C_PKT_GENERAL_INFO 12 0x00100000u 0u with
    | Rtw88.Rtw88Ok _ -> checkEq "h2c: H2CQ packet delivered" dev.H2cPktCount 1
    | Rtw88.Rtw88Err e -> check "h2c: H2CQ send" false $"{e}"
    checkEq "h2c: sendScanNotify(true) box 0" (Rtw88.sendScanNotify st true) (Rtw88.Rtw88Ok 0)
    checkEq "h2c: sendMediaStatusRpt box 1" (Rtw88.sendMediaStatusRpt st true 0uy) (Rtw88.Rtw88Ok 1)
    checkEq "h2c: sendPowerMode(false) box 2" (Rtw88.sendPowerMode st false) (Rtw88.Rtw88Ok 2)

    // IRQ should be asserted for H2CDOK + ROK (beacon emitted by scan)
    check "irq: asserted on scan beacon RX" mem.IrqLine "IRQ line not asserted"
    let struct (s0, _, s3) = Rtw88.readAndClearInterrupts st
    check "irq: ROK & H2CDOK bits observed & cleared" ((s0 &&& Rtw88.IMR_ROK) <> 0u && (s3 &&& Rtw88.IMR_H2CDOK) <> 0u && not mem.IrqLine) $"s0=0x{s0:x} s3=0x{s3:x} irq={mem.IrqLine}"

    // Reap scan beacon
    let rxScratch = Array.zeroCreate<byte> 2048
    match Rtw88.reapRxFrameInto st rxScratch 0 with
    | Rtw88.Rtw88Ok (Some meta) ->
        match Rtw88.tryParseBeacon rxScratch meta.PayloadLen with
        | Some bcn ->
            checkEq "scan: beacon SSID" (System.Text.Encoding.ASCII.GetString bcn.Ssid) "RBT-EVANS-5G"
            checkEq "scan: beacon channel" bcn.Channel 36
            checkEq "scan: beacon BSSID" bcn.Bssid apBssid
            check "scan: RSSI extracted from PHY status" (meta.RssiDbm <= -30 && meta.RssiDbm >= -90) $"rssi={meta.RssiDbm}"
        | None -> check "scan: beacon parse" false "failed to parse beacon"
    | other -> check "scan: reap beacon" false $"{other}"

    // Probe Request -> Probe Response, Auth Request -> Auth Response, Assoc Request -> Assoc Response
    let buildMgmt (fc: int) =
        let f = Array.zeroCreate<byte> 30
        Le.put16 f 0 fc
        Array.blit apBssid 0 f 4 6
        Array.blit staMac 0 f 10 6
        Array.blit apBssid 0 f 16 6
        f

    check "mgmt: TX ProbeReq" (match Rtw88.submitTxPacket st Rtw88.TXQ_MGMT Rtw88.QSEL_MGMT 0u false true 0x04u 0u false (buildMgmt 0x0040) 0 30 with Rtw88.Rtw88Ok _ -> true | _ -> false) "probe tx failed"
    match Rtw88.reapRxFrameInto st rxScratch 0 with
    | Rtw88.Rtw88Ok (Some meta) -> checkEq "mgmt: RX ProbeResp FC=0x0050" (Le.u16 rxScratch 0) 0x0050
    | other -> check "mgmt: RX ProbeResp" false $"{other}"

    check "mgmt: TX AuthReq" (match Rtw88.submitTxPacket st Rtw88.TXQ_MGMT Rtw88.QSEL_MGMT 0u false true 0x04u 0u false (buildMgmt 0x00B0) 0 30 with Rtw88.Rtw88Ok _ -> true | _ -> false) "auth tx failed"
    match Rtw88.reapRxFrameInto st rxScratch 0 with
    | Rtw88.Rtw88Ok (Some meta) -> checkEq "mgmt: RX AuthResp seq=2 status=0" (Le.u16 rxScratch 0, Le.u16 rxScratch 26, Le.u16 rxScratch 28) (0x00B0, 2, 0)
    | other -> check "mgmt: RX AuthResp" false $"{other}"

    check "mgmt: TX AssocReq" (match Rtw88.submitTxPacket st Rtw88.TXQ_MGMT Rtw88.QSEL_MGMT 0u false true 0x04u 0u false (buildMgmt 0x0000) 0 30 with Rtw88.Rtw88Ok _ -> true | _ -> false) "assoc tx failed"
    match Rtw88.reapRxFrameInto st rxScratch 0 with
    | Rtw88.Rtw88Ok (Some meta) -> checkEq "mgmt: RX AssocResp status=0 AID=1" (Le.u16 rxScratch 0, Le.u16 rxScratch 26, Le.u16 rxScratch 28 &&& 0x3FFF) (0x0010, 0, 1)
    | other -> check "mgmt: RX AssocResp" false $"{other}"

    // Reap MGMT TX completions
    checkEq "mgmt: reapTxCompletions = 3" (Rtw88.reapTxCompletions st Rtw88.TXQ_MGMT) (Rtw88.Rtw88Ok 3)

    // Data TX/RX zero-alloc loopback burst (64 frames across ring wraparound!)
    dev.LoopbackEnabled <- true
    let txFrame = Array.init 128 (fun i -> byte ((i * 7 + 3) &&& 0xFF))
    Le.put16 txFrame 0 0x0108 // 802.11 Data frame, ToDS
    let mutable allOk = true
    for iter in 0 .. 63 do
        txFrame.[30] <- byte iter
        match Rtw88.submitTxPacket st Rtw88.TXQ_BE Rtw88.QSEL_TID0 0u false false 0u 0u true txFrame 0 txFrame.Length with
        | Rtw88.Rtw88Ok _ -> ()
        | Rtw88.Rtw88Err _ -> allOk <- false
        let _ = Rtw88.reapTxCompletions st Rtw88.TXQ_BE
        match Rtw88.reapRxFrameInto st rxScratch 0 with
        | Rtw88.Rtw88Ok (Some meta) ->
            if meta.PayloadLen <> txFrame.Length || rxScratch.[30] <> byte iter then allOk <- false
        | _ -> allOk <- false
    check "data: 64-frame zero-alloc TX/RX ring wraparound loopback" allOk $"tx={st.TxSubmitted} rx={st.RxReceived}"
    checkEq "data: zero TXD checksum errors" dev.TxChecksumErrors 0

    // C2H RX packet delivery
    let c2h = [| 0x0Cuy; 0x07uy; 0x10uy; 0x00uy; 0x01uy; 0x02uy |] // C2H_RA_RPT
    check "c2h: inject C2H onto RX ring" (dev.InjectC2hEvent c2h) "c2h inject failed"
    match Rtw88.reapRxFrameInto st rxScratch 0 with
    | Rtw88.Rtw88Ok (Some meta) when meta.IsC2h ->
        match Rtw88.parseC2hEvent rxScratch meta.PayloadLen with
        | Some ev -> checkEq "c2h: parsed ID=0x0C Seq=7" (ev.Id, ev.Seq, ev.Payload.Length) (0x0Cuy, 0x07uy, 4)
        | None -> check "c2h: parse" false "parse failed"
    | other -> check "c2h: reap" false $"{other}"

// ---------------------------------------------------------------------------
// 7. Reset / FLR recovery & DMA fault handling
// ---------------------------------------------------------------------------
let testResetAndFaultRecovery () =
    let mem = TestHostMem(0x200000)
    let dev = Rtw88Device(mem)
    let st, pci = makeDriver mem dev
    Rtw88.probePci pci |> ignore
    setupAllRings st
    Rtw88.powerOn st |> ignore
    Rtw88.downloadFirmware st (buildSyntheticFw 1024 2048) |> ignore
    Rtw88.enableInterrupts st Rtw88.IMR_DEFAULT_0 Rtw88.IMR_DEFAULT_1 Rtw88.IMR_DEFAULT_3

    // Trigger PCIe FLR -> device resets cleanly
    dev.Pci.Write(0x78, 2, 0x8000u)
    check "reset: PCIe FLR resets poweredOn/fwReady/IRQs" (not dev.PoweredOn && not dev.FwReady && not mem.IrqLine) "FLR did not reset state"

    // Re-bring up after FLR
    setupAllRings st
    checkEq "reset: powerOn after FLR" (Rtw88.powerOn st) (Rtw88.Rtw88Ok ())
    check "reset: firmware reload after FLR" (match Rtw88.downloadFirmware st (buildSyntheticFw 1024 2048) with Rtw88.Rtw88Ok _ -> true | _ -> false) "reload failed"
    checkEq "reset: initMacAndLlt after FLR" (Rtw88.initMacAndLlt st) (Rtw88.Rtw88Ok ())

[<EntryPoint>]
let main _ =
    testPciProbe ()
    testPowerSequence ()
    testEfuse ()
    testFirmwareDownload ()
    testMacLltChannelAndCam ()
    testScanAssocAndDataPath ()
    testResetAndFaultRecovery ()
    printfn "=== FakeRtw88.Tests: %d passed, %d failed ===" passed failed
    if failed = 0 then 0 else 1
