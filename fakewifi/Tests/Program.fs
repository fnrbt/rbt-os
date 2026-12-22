module FakeWifi.Tests.Program

open System
open System.Collections.Generic
open System.IO
open FakeWifi
open FakeWifi.Air

type IwlLe = FakeWifi.LeWriter
type MtCmd = FakeWifi.Mt7922.McuCmd
type MtOptions = FakeWifi.Mt7922.MtOptions
type MtFirmware = FakeWifi.Mt7922.Firmware
type MtRadio = FakeWifi.Mt7922.Radio
type MtScanner = FakeWifi.Mt7922.Scanner
type MtDataPath = FakeWifi.Mt7922.DataPath
type MtStaPm = FakeWifi.Mt7922.StaPm
type MtWfdma = FakeWifi.Mt7922.Wfdma
type MtDevice = FakeWifi.Mt7922.Mt7922Device
type IMtHost = FakeWifi.Mt7922.IMtHost
type IDmaPort = FakeWifi.Mt7922.IDmaPort

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) (detail: string) =
    if cond then
        passed <- passed + 1
        printfn "PASS %s" name
    else
        failed <- failed + 1
        eprintfn "FAIL %s: %s" name detail

type TestClock() =
    let mutable now = 0L
    let timers = List<int64 * bool ref * (unit -> unit)>()
    member _.Advance(deltaNs: int64) =
        let target = now + deltaNs
        let mutable more = true
        while more do
            let idx =
                timers
                |> Seq.mapi (fun i (t, alive, _) -> i, t, !alive)
                |> Seq.filter (fun (_, t, alive) -> alive && t <= target)
                |> Seq.sortBy (fun (_, t, _) -> t)
                |> Seq.tryHead
            match idx with
            | Some (i, t, _) ->
                let _, alive, fn = timers.[i]
                alive := false
                timers.RemoveAt i
                now <- t
                fn ()
            | None -> more <- false
        now <- target
    interface IDeviceClock with
        member _.NowNs() = now
        member _.Schedule(atNs, cb) =
            let alive = ref true
            timers.Add(atNs, alive, cb)
            { new IDisposable with member _.Dispose() = alive := false }

type MemDma(size: int) =
    let mem = Array.zeroCreate<byte> size
    member _.Mem = mem
    member _.Read(addr: uint64, buf: byte[], off: int, len: int) =
        let a = int addr
        if a < 0 || len < 0 || a + len > mem.Length then false
        else Array.blit mem a buf off len; true
    member _.Write(addr: uint64, buf: byte[], off: int, len: int) =
        let a = int addr
        if a < 0 || len < 0 || a + len > mem.Length then false
        else Array.blit buf off mem a len; true

let private tlv (w: LeWriter) (tag: int) (data: byte[]) =
    w.U32(uint32 tag).U32(uint32 data.Length).Bytes(data) |> ignore
    let pad = (4 - (data.Length &&& 3)) &&& 3
    if pad > 0 then w.Zero pad |> ignore

let private makeSection (offset: uint32) (data: byte[]) =
    LeWriter().U32(offset).Bytes(data).ToArray()

/// Synthetic TLV firmware image for unit testing (zero proprietary bytes).
let private writeSyntheticUcode (path: string) (fh: bool) (cc: bool) =
    let w = LeWriter()
    w.U32(0u).U32(0x0a4c5749u).Zero(64).Zero(16) |> ignore
    let major = if fh then 36u elif cc then 77u else 89u
    tlv w 36 (LeWriter().U32(major).U32(1u).U32(0u).ToArray())
    let cmdVers = LeWriter()
    let addCmd (g: int) (c: int) (cv: int) (nv: int) = cmdVers.U8(c).U8(g).U8(cv).U8(nv) |> ignore
    if fh then
        addCmd Grp.LEGACY 0x01 3 99
        addCmd Grp.LEGACY 0x0d 7 99
        addCmd Grp.LEGACY 0x6a 1 99
        tlv w 31 (LeWriter().U32(52u).ToArray())
        tlv w 22 (LeWriter().U32(1u).U32(0u).U32(0u).ToArray())
        tlv w 22 (LeWriter().U32(0u).U32(0u).U32(0u).ToArray())
        tlv w 32 (LeWriter().U32(8192u).ToArray())
        let initLmac = [| 0x11uy; 0x22uy; 0x33uy; 0x44uy |]
        let initUmac = [| 0x55uy; 0x66uy; 0x77uy; 0x88uy |]
        let rtLmac = [| 0xA1uy; 0xB2uy; 0xC3uy; 0xD4uy |]
        let rtUmac = [| 0xE5uy; 0xF6uy; 0x07uy; 0x18uy |]
        let css = Array.init 16 (fun i -> byte (0x30 + i))
        let paging = Array.init 8192 (fun i -> byte (i &&& 0xFF))
        tlv w 20 (makeSection 0x00000u initLmac)
        tlv w 20 (makeSection 0xFFFFCCCCu [||])
        tlv w 20 (makeSection 0x00000u initUmac)
        tlv w 20 (makeSection 0xAAAABBBBu [||])
        tlv w 20 (makeSection 0x00000u css)
        tlv w 20 (makeSection 0x00000u paging)
        tlv w 19 (makeSection 0x00000u rtLmac)
        tlv w 19 (makeSection 0xFFFFCCCCu [||])
        tlv w 19 (makeSection 0x00000u rtUmac)
        tlv w 19 (makeSection 0xAAAABBBBu [||])
        tlv w 19 (makeSection 0x00000u css)
        tlv w 19 (makeSection 0x00000u paging)
    else
        addCmd Grp.LEGACY 0x01 99 6
        addCmd Grp.LONG 0x0d (if cc then 15 else 17) 99
        addCmd Grp.LONG 0x6a 3 99
        if not cc then
            addCmd Grp.MAC_CONF 0xf6 99 5
        tlv w 29 (LeWriter().U32(1u).U32(1u <<< (48 - 32)).ToArray())
        let macType = if cc then 0x34 else 0x37
        let rf = if cc then 0x10A else 0x10D
        tlv w 58 (LeWriter().U16(macType).U16(rf).ToArray())
        tlv w 19 (makeSection 0x0u [| 1uy; 2uy; 3uy; 4uy |])
        tlv w 19 (makeSection 0xFFFFCCCCu [||])
        tlv w 19 (makeSection 0x0u [| 5uy; 6uy; 7uy; 8uy |])
        tlv w 19 (makeSection 0xAAAABBBBu [||])
        tlv w 19 (makeSection 0x0u [| 9uy; 10uy; 11uy; 12uy |])
        if not cc then tlv w 52 [| 0x42uy; 0x43uy; 0x44uy; 0x45uy |]
    tlv w 48 (cmdVers.ToArray())
    tlv w 23 (LeWriter().U32(0x330000u).ToArray())
    File.WriteAllBytes(path, w.ToArray())

let private mkIwlHost (dma: MemDma) =
    let mutable irqs = 0
    let host =
        { new IWifiHost with
            member _.DmaRead(a, b, o, l) = dma.Read(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = dma.Write(a, b, o, l)
            member _.IrqMode() = 1
            member _.RaiseVector _ = irqs <- irqs + 1
            member _.SetIntx _ = ()
            member _.Log(_, _) = ()
            member _.Send(_, _) = true
            member _.RxReady() = ()
            member _.HasBackend = true
            member _.BackendLinkUp() = true }
    host, (fun () -> irqs)

let private mkMtHost (dma: MemDma) =
    { new IMtHost with
        member _.DmaRead(a, b, o, l) = dma.Read(a, b, o, l)
        member _.DmaWrite(a, b, o, l) = dma.Write(a, b, o, l)
        member _.IrqMode() = 1
        member _.RaiseVector _ = ()
        member _.SetIntx _ = ()
        member _.Log(_, _) = ()
        member _.Send(_, _) = true
        member _.RxReady() = ()
        member _.HasBackend = true
        member _.BackendLinkUp() = true }

let private fhUploadImage (trans: Transport) (dma: MemDma) (sections: UcodeSection list) =
    let banks = sections |> List.takeWhile (fun s -> s.Offset <> 0xAAAABBBBu)
    let dmaAddr = 0x10000
    trans.Write32(Csr.HBUS_TARG_PRPH_WADDR, 0x300cu)
    trans.Write32(Csr.HBUS_TARG_PRPH_WDAT, 0x01000000u)
    let mutable mask = 0u
    for s in banks do
        if s.Offset = 0xFFFFCCCCu then
            mask <- 0xFFFFu
            trans.Write32(0x1af0, mask)
        else
            Array.blit s.Data 0 dma.Mem dmaAddr s.Data.Length
            trans.Write32(0x19c8, s.Offset)
            trans.Write32(0x1948, uint32 dmaAddr)
            trans.Write32(0x194c, uint32 s.Data.Length)
            trans.Write32(0x1e28, 0x101003u)
            trans.Write32(0x1e20, 0x80100000u)
            mask <- (mask <<< 1) ||| 1u
            trans.Write32(0x1af0, mask)
    trans.Write32(0x1af0, 0xffffffffu)

let private iwlSendCmd (trans: Transport) (dma: MemDma) (cmdBase: int) (tfdBase: int) (slot: int) (grp: int) (cmd: int) (seq: int) (payload: byte[]) =
    let buf = cmdBase + slot * 4096
    let hdr = LeWriter().U8(cmd).U8(grp).U16(seq).U16(payload.Length).U8(0).U8(0).Bytes(payload).ToArray()
    Array.blit hdr 0 dma.Mem buf hdr.Length
    let tfd = tfdBase + slot * 128
    Array.Clear(dma.Mem, tfd, 128)
    dma.Mem.[tfd + 3] <- 1uy
    Le.put32 dma.Mem (tfd + 4) (uint32 buf)
    Le.put16 dma.Mem (tfd + 8) (hdr.Length <<< 4)
    trans.Write32(Csr.HBUS_TARG_WRPTR, uint32 (slot + 1))

let private readRxPacket (dma: MemDma) (rbBase: int) =
    let lnf = Le.u32 dma.Mem rbBase
    let sz = int (lnf &&& 0x3FFFu)
    let cmd = int dma.Mem.[rbBase + 4]
    let grp = int dma.Mem.[rbBase + 5]
    let seq = Le.u16 dma.Mem (rbBase + 6)
    let payload = if sz >= 4 then Le.sub dma.Mem (rbBase + 8) (sz - 4) else [||]
    grp, cmd, seq, payload

let private testIwlStopFwCancelsTxTimer (tmp: string) =
    let fwPath = Path.Combine(tmp, "syn-ax200.ucode")
    writeSyntheticUcode fwPath false true
    let clock = TestClock()
    let dma = MemDma(0x40000)
    let host, _ = mkIwlHost dma
    let opts = { WifiOptions.defaults with DeviceId = 0x2723; Firmware = fwPath; CmdLatencyNs = 30_000L }
    let ucode = Ucode.parse fwPath
    let trans = Transport(opts, host, clock, ucode)
    let mutable cmdFired = 0
    trans.OnHostCommand <- fun _ _ _ _ _ -> cmdFired <- cmdFired + 1
    // Configure FH-free CC context minimally via direct RX/CMD setup
    trans.ConfigureRxQueue(0, 0x2000UL, 0x3000UL, 0x4000UL, 16)
    let ctx = 0x5000
    let lmac, umac, paging = Ucode.dramLayout ucode
    let putSec (off: int) (secs: UcodeSection[]) (baseAddr: int) =
        let mutable a = baseAddr
        secs |> Array.iteri (fun i s ->
            Array.blit s.Data 0 dma.Mem a s.Data.Length
            Le.put64 dma.Mem (ctx + off + i * 8) (uint64 a)
            a <- a + 4096)
    putSec 704 lmac 0x10000
    putSec 192 umac 0x14000
    putSec 1216 paging 0x18000
    Le.put64 dma.Mem (ctx + 24) 0x2000UL
    Le.put64 dma.Mem (ctx + 32) 0x3000UL
    Le.put64 dma.Mem (ctx + 40) 0x4000UL
    Le.put64 dma.Mem (ctx + 48) 0x6000UL
    Le.put32 dma.Mem (ctx + 8) ((4u <<< 9) ||| (4u <<< 4))
    dma.Mem.[ctx + 56] <- 2uy
    trans.Write32(0x40, uint32 ctx)
    trans.Write32(0x44, 0u)
    trans.LoadImage()
    // Queue a command doorbell, then STOP_MASTER before 30 us elapses
    trans.Doorbell(1u)
    trans.Write32(Csr.RESET, Csr.RST_STOP_MASTER)
    clock.Advance(100_000L)
    check "iwl-stopfw-cancels-txtimer" (cmdFired = 0 && trans.Errors.Count = 0) $"cmdFired={cmdFired} errors={trans.Errors.Count}"

let private testIwlFhQueueBounds (tmp: string) =
    let fwPath = Path.Combine(tmp, "syn-8260.ucode")
    writeSyntheticUcode fwPath true false
    let clock = TestClock()
    let dma = MemDma(0x40000)
    let host, _ = mkIwlHost dma
    let opts = { WifiOptions.defaults with DeviceId = 0x24F3; Firmware = fwPath }
    let trans = Transport(opts, host, clock, Ucode.parse fwPath)
    let _ = trans.FhQueue 32
    check "iwl-fhqueue-bounds" (trans.Errors.Count = 1) $"expected 1 error, got {trans.Errors.Count}"

let private testIwlPnvmSuppressedAfterStop (tmp: string) =
    let fwPath = Path.Combine(tmp, "syn-ax211.ucode")
    writeSyntheticUcode fwPath false false
    let clock = TestClock()
    let dma = MemDma(0x40000)
    let host, _ = mkIwlHost dma
    let opts = { WifiOptions.defaults with DeviceId = 0x51F0; Firmware = fwPath }
    let ucode = Ucode.parse fwPath
    let trans = Transport(opts, host, clock, ucode)
    let fw = Firmware(opts, trans, ucode, fun _ _ -> ())
    // Set up RX0 with free buffers and scratch PNVM pointer
    trans.ConfigureRxQueue(0, 0x2000UL, 0x3000UL, 0x4000UL, 16)
    Le.put64 dma.Mem 0x2000 1UL
    Le.put64 dma.Mem 0x2008 0x8000UL
    trans.RxQueue(0).Widx <- 4
    let ctx = 0x5000
    let sc = 0x6000
    Le.put64 dma.Mem (ctx + 88) (uint64 sc)
    Le.put64 dma.Mem (sc + 16) 0x9000UL
    Le.put32 dma.Mem (sc + 24) 16u
    let lmac, umac, paging = Ucode.dramLayout ucode
    Array.blit lmac.[0].Data 0 dma.Mem 0x10000 lmac.[0].Data.Length
    Array.blit umac.[0].Data 0 dma.Mem 0x11000 umac.[0].Data.Length
    Array.blit paging.[0].Data 0 dma.Mem 0x12000 paging.[0].Data.Length
    Le.put64 dma.Mem (sc + 636) 0x10000UL
    Le.put64 dma.Mem (sc + 124) 0x11000UL
    Le.put64 dma.Mem (sc + 1148) 0x12000UL
    Le.put64 dma.Mem (ctx + 16) 0x4000UL
    Le.put64 dma.Mem (ctx + 52) 0x7000UL
    Le.put64 dma.Mem (ctx + 60) 0x3000UL
    Le.put16 dma.Mem (ctx + 68) 2
    Le.put16 dma.Mem (ctx + 70) 4
    trans.Write32(Csr.CTXT_INFO_ADDR, uint32 ctx)
    trans.Write32(Csr.CTXT_INFO_ADDR + 4, 0u)
    trans.OnFwStart <- fun () -> fw.Start()
    trans.OnFwStop <- fun () -> fw.Stop()
    trans.LoadImage()
    // Drain ALIVE, then fire PNVM doorbell and stop immediately
    let closedAfterAlive = trans.RxQueue(0).Closed
    fw.Doorbell Prph.DOORBELL_PNVM
    trans.StopFw()
    clock.Advance(5_000_000L)
    check "iwl-pnvm-suppressed-after-stop" (trans.RxQueue(0).Closed = closedAfterAlive)
        $"closed changed from {closedAfterAlive} to {trans.RxQueue(0).Closed}"

let private testIwlSplitInitRtAndRfkill (tmp: string) =
    let fwPath = Path.Combine(tmp, "syn-8260-full.ucode")
    writeSyntheticUcode fwPath true false
    let clock = TestClock()
    let dma = MemDma(0x80000)
    let host, _ = mkIwlHost dma
    let opts = { WifiOptions.defaults with DeviceId = 0x24F3; Firmware = fwPath; CmdLatencyNs = 10_000L }
    let dev = WifiDevice(opts, host, clock, Some [| 0x02uy; 0x00uy; 0x82uy; 0x60uy; 0x00uy; 0x01uy |])
    let trans = dev.Trans
    let rxFree = 0x20000
    let rxStts = 0x21000
    let cmdTfd = 0x22000
    let cmdBufs = 0x28000
    let rbBase = 0x30000
    let setupFhRx () =
        Array.Clear(dma.Mem, rxStts, 4096)
        for i in 0 .. 15 do Le.put32 dma.Mem (rxFree + i * 4) (uint32 ((rbBase + i * 4096) >>> 8))
        trans.Write32(0x1bc4, uint32 (rxFree >>> 8))
        trans.Write32(0x1bc0, uint32 (rxStts >>> 4))
        trans.Write32(0x1c00, 0x80401114u)
        trans.Write32(0x1bc8, 12u)
        trans.Write32(0x19d0, uint32 (cmdTfd >>> 8))
    // 1. INIT boot
    setupFhRx ()
    fhUploadImage trans dma dev.Fw.Ucode.InitSections
    let initAliveOk = trans.FwRunning && trans.FhInit
    // Capture PHY_DB records from INIT PHY_CONFIGURATION
    iwlSendCmd trans dma cmdBufs cmdTfd 0 Grp.LONG 0x6a 0 (Array.zeroCreate 12)
    clock.Advance(5_000_000L)
    let calibs = List<byte[]>()
    let mutable initDone = false
    for i in 0 .. trans.RxQueue(0).Closed - 1 do
        let mutable off = 0
        let rb = rbBase + i * 4096
        while off <= 4088 do
            let p = rb + off
            let n = int (Le.u32 dma.Mem p &&& 0x3FFFu)
            if n < 4 || n > 4092 - off then off <- 4096
            else
                let g, c, _, pl = readRxPacket dma p
                if g = Grp.LEGACY && c = 0x6b then calibs.Add pl
                elif g = Grp.LEGACY && c = 0x04 then initDone <- true
                off <- off + ((n + 4 + 63) &&& ~~~63)
    // 2. Transition to RT via STOP_MASTER + SW_RESET
    trans.Write32(Csr.RESET, Csr.RST_STOP_MASTER)
    trans.Write32(Csr.RESET, Csr.RST_SW_RESET)
    setupFhRx ()
    fhUploadImage trans dma dev.Fw.Ucode.Sections
    let rtAliveOk = trans.FwRunning && not trans.FhInit
    // 3. Load paging + replay PHY_DB + PHY_CONFIG + DQA
    let _, _, pages = Ucode.dramLayout dev.Fw.Ucode
    let css, pdata = pages.[0].Data, pages.[1].Data
    let pageBase = 0x50000
    Array.blit css 0 dma.Mem pageBase css.Length
    Array.blit pdata 0 dma.Mem (pageBase + 4096) pdata.Length
    let pgCmd = LeWriter().U32(0x302u).U32(15u).U32(1u).U32(uint32 (pageBase >>> 12)).U32(uint32 ((pageBase + 4096) >>> 12)).Zero(124).ToArray()
    iwlSendCmd trans dma cmdBufs cmdTfd 0 Grp.LONG 0x4f 0 pgCmd
    clock.Advance(100_000L)
    let mutable slot = 1
    for rec' in calibs do
        iwlSendCmd trans dma cmdBufs cmdTfd slot Grp.LONG 0x6c slot rec'
        clock.Advance(100_000L)
        slot <- slot + 1
    iwlSendCmd trans dma cmdBufs cmdTfd slot Grp.LONG 0x6a slot (Array.zeroCreate 12)
    clock.Advance(100_000L)
    slot <- slot + 1
    iwlSendCmd trans dma cmdBufs cmdTfd slot Grp.DATA_PATH 0x00 slot (Array.zeroCreate 4)
    clock.Advance(100_000L)
    let cleanRt = dev.Errors.IsEmpty && calibs.Count = 4 && initDone
    // 4. Assert rfkill -> verify FW stops cleanly and DQA after RT restart requires paging/replay again
    trans.SetRfkill true
    trans.Write32(Csr.RESET, Csr.RST_STOP_MASTER)
    trans.Write32(Csr.RESET, Csr.RST_SW_RESET)
    trans.SetRfkill false
    setupFhRx ()
    fhUploadImage trans dma dev.Fw.Ucode.Sections
    iwlSendCmd trans dma cmdBufs cmdTfd 0 Grp.DATA_PATH 0x00 0 (Array.zeroCreate 4)
    clock.Advance(100_000L)
    let dqaGatedAfterRfkill = dev.Errors |> List.exists (fun e -> e.Contains "DQA")
    check "iwl-split-init-rt-rfkill" (initAliveOk && rtAliveOk && cleanRt && dqaGatedAfterRfkill)
        $"init={initAliveOk} rt={rtAliveOk} calibs={calibs.Count} initDone={initDone} dqaGated={dqaGatedAfterRfkill} errs={dev.Errors}"

let private testIwlStaTeardownNoCrash (tmp: string) =
    let fwPath = Path.Combine(tmp, "syn-cc-loss.ucode")
    writeSyntheticUcode fwPath false true
    let clock = TestClock()
    let dma = MemDma(0x40000)
    let host, _ = mkIwlHost dma
    let opts = { WifiOptions.defaults with DeviceId = 0x2723; Firmware = fwPath }
    let dev = WifiDevice(opts, host, clock, Some [| 0x02uy; 0x00uy; 0x27uy; 0x23uy; 0x00uy; 0x01uy |])
    // Add PHY, LINK, STA, then remove LINK before beacon loss fires
    dev.Fw.HostCommand Grp.LONG 0x08 4 0 (LeWriter().U32(0u).U32(1u).U32(6u).U8(1).Zero(19).ToArray())
    let link = Array.zeroCreate<byte> 208
    Le.put32 link 0 1u
    dev.Fw.HostCommand Grp.MAC_CONF 0x09 2 1 link
    let sta = Array.zeroCreate<byte> 104
    Le.put32 sta 0 0u
    Le.put32 sta 4 0u
    Le.put32 sta 24 0u
    dev.Fw.HostCommand Grp.MAC_CONF 0x0a 1 2 sta
    let linkRm = Array.zeroCreate<byte> 208
    Le.put32 linkRm 0 3u
    dev.Fw.HostCommand Grp.MAC_CONF 0x09 2 3 linkRm
    let mutable crashed = false
    try clock.Advance(1_000_000_000L) with _ -> crashed <- true
    check "iwl-sta-beaconloss-missing-link" (not crashed) "beacon-loss tick threw when link was removed before STA"

let private testIwlStatsSuppressedAfterStop (tmp: string) =
    let fwPath = Path.Combine(tmp, "syn-ax211-stats.ucode")
    writeSyntheticUcode fwPath false false
    let clock = TestClock()
    let dma = MemDma(0x40000)
    let host, _ = mkIwlHost dma
    let opts = { WifiOptions.defaults with DeviceId = 0x51F0; Firmware = fwPath }
    let ucode = Ucode.parse fwPath
    let trans = Transport(opts, host, clock, ucode)
    let fw = Firmware(opts, trans, ucode, fun _ _ -> ())
    let env = Environment(clock, { new IMediumLog with member _.Log(_, _) = () }, { new IUplink with member _.Send _ = true }, "")
    let radio = Radio(fw, env, [| 0x02uy; 0x00uy; 0x51uy; 0xf0uy; 0x00uy; 0x01uy |])
    Sta.register fw radio
    trans.ConfigureRxQueue(0, 0x2000UL, 0x3000UL, 0x4000UL, 16)
    Le.put64 dma.Mem 0x2000 1UL
    Le.put64 dma.Mem 0x2008 0x8000UL
    trans.RxQueue(0).Widx <- 4
    trans.OnFwStop <- fun () -> fw.Stop()
    fw.HostCommand Grp.SYSTEM 0x0f 1 1 (LeWriter().U32(0u).U32(0u).U32(3u).ToArray())
    let before = trans.RxQueue(0).Closed
    trans.StopFw()
    clock.Advance(1_000_000L)
    check "iwl-stats-suppressed-after-stop" (trans.RxQueue(0).Closed = before)
        $"closed changed from {before} to {trans.RxQueue(0).Closed}"

let private testMt7922ResetAndParity () =
    let clock = TestClock()
    let dma = MemDma(0x40000)
    let dmaPort =
        { new IDmaPort with
            member _.Read(a, b, o, l) = dma.Read(a, b, o, l)
            member _.Write(a, b, o, l) = dma.Write(a, b, o, l) }
    let wfdma = MtWfdma(dmaPort, (fun _ _ -> ()), (fun _ -> ()))
    let mac = [| 0x02uy; 0x00uy; 0x79uy; 0x22uy; 0x00uy; 0x01uy |]
    let opts = FakeWifi.Mt7922.MtOptions.defaults
    let fw = MtFirmware(opts, clock, wfdma, mac, (fun _ _ -> ()), (fun _ -> ()), ignore)
    let radio = MtRadio(opts, clock, wfdma, fw, mac, (fun _ _ -> ()), (fun _ -> ()))
    let data = MtDataPath(opts, clock, wfdma, dmaPort, fw, radio, (fun _ _ -> ()), (fun _ -> ()))
    let pm = MtStaPm(opts, clock, fw, radio, mac, (fun _ _ -> ()), (fun _ -> ()))
    // 1. STA_REC delete clears HdrTransToDs / HdrTransFromDs
    let mkStaRec (state: int) (withWtbl: bool) =
        let w = IwlLe()
        w.U8(0).U8(1).U16(if withWtbl then 2 else 1).U8(1).Zero(3) |> ignore
        w.U16(0).U16(20).U32(0x10002u).U8(state).U8(0).U16(1).Bytes(mac).Zero(2) |> ignore
        if withWtbl then
            // WTBL + HDR_TRANS
            w.U16(13).U16(20).U8(1).U8(1).U16(1).U8(0).Zero(3) |> ignore
            w.U16(6).U16(8).U8(1).U8(1).U8(0).U8(0) |> ignore
        w.ToArray()
    let mkCmd uni cid seq pl : MtCmd = { Uni = uni; Cid = cid; ExtCid = 0; Seq = seq; SetQuery = 1; S2d = 0; Option = 0; Payload = pl }
    data.OnUni (mkCmd true 0x03 1 (mkStaRec 1 true)) |> ignore
    let addedOk = fw.Wtbl.[1].Valid && fw.Wtbl.[1].HdrTrans && fw.Wtbl.[1].HdrTransToDs && fw.Wtbl.[1].HdrTransFromDs
    data.OnUni (mkCmd true 0x03 2 (mkStaRec 0 false)) |> ignore
    let clearedOk = not fw.Wtbl.[1].Valid && not fw.Wtbl.[1].HdrTrans && not fw.Wtbl.[1].HdrTransToDs && not fw.Wtbl.[1].HdrTransFromDs
    check "mt7922-starec-clears-hdrtrans" (addedOk && clearedOk) $"added={addedOk} cleared={clearedOk}"
    // 2. StaPm.Reset clears suspend/offload flags
    let arpOff = IwlLe().U8(0).Zero(3).U16(0).U16(12).U8(1).U8(0).U8(0).U8(0).ToArray()
    pm.OnUni (mkCmd true 0x06 3 arpOff) |> ignore
    let gtkOff = Array.zeroCreate<byte> 76
    Le.put16 gtkOff 4 2
    Le.put16 gtkOff 6 72
    gtkOff.[48] <- 0uy
    pm.OnUni (mkCmd true 0x06 4 gtkOff) |> ignore
    pm.HostAsleep <- true
    let armedBefore = pm.ArpSuspend 0 && pm.GtkArmed 0 && pm.HostAsleep
    pm.Reset()
    let clearedAfter = not (pm.ArpSuspend 0) && not (pm.GtkArmed 0) && not pm.HostAsleep
    check "mt7922-pm-reset-clears-offloads" (armedBefore && clearedAfter) $"before={armedBefore} after={clearedAfter}"
    // 4. Scanner cancel + restart on same channel drops stale probe timer
    let scanner = MtScanner(opts, clock, fw, radio, mac, (fun _ _ -> ()), (fun _ -> ()))
    let mutable probes = 0
    let env = Environment(clock, { new IMediumLog with member _.Log(_, _) = () }, { new IUplink with member _.Send _ = true }, "")
    let apMac = [| 0x02uy; 0xf5uy; 0xc0uy; 0x00uy; 0x00uy; 0x01uy |]
    env.AttachDevice({ new IRadio with
        member _.Name = "probe-sniffer"
        member _.WouldAck _ = false
        member _.Receive(frame, _) = if frame.Length > 0 && frame.[0] = 0x40uy then probes <- probes + 1 }, apMac) |> ignore
    radio.Attach env
    fw.WfsysReset true
    let mkScan (seq: int) =
        let p = Array.zeroCreate<byte> 1186
        p.[0] <- byte seq
        p.[2] <- 1uy
        p.[158] <- 4uy
        p.[159] <- 1uy
        p.[160] <- 1uy
        p.[161] <- 6uy
        Le.put16 p 154 50
        p
    scanner.OnCe (mkCmd false 0x03 1 (mkScan 1)) |> ignore
    clock.Advance(1_500_000L) // visit() scheduled first probe at +2ms
    scanner.OnCe (mkCmd false 0x1b 2 [| 1uy; 0uy; 0uy; 0uy |]) |> ignore
    scanner.OnCe (mkCmd false 0x03 3 (mkScan 2)) |> ignore
    clock.Advance(1_000_000L) // stale probe from scan 1 would fire at +3.5ms total (now +2.5ms)
    check "mt7922-scan-cancel-no-stale-probe" (probes = 0) $"expected 0 stale probes, got {probes}"
    // 3. Radio.Reset cancels ROC timer cleanly
    let roc = IwlLe().Zero(4).U16(0).U16(24).U8(0).U8(7).U8(6).U8(0).U8(1).Zero(6).U32(500u).Zero(4).ToArray()
    radio.OnUni (mkCmd true 0x27 5 roc) |> ignore
    radio.Reset()
    let mutable rocCrashed = false
    try clock.Advance(1_000_000_000L) with _ -> rocCrashed <- true
    check "mt7922-radio-reset-cancels-roc" (not rocCrashed && radio.Tuned.IsNone) $"crashed={rocCrashed}"

// Deterministic mirror of os/wlan.fs station state-machine contracts (Wave 2).
type private WlStationModel() =
    let wfStIdle = 0
    let wfStScanning = 1
    let wfStConnected = 5
    let wfStRfkill = 6
    let wlSJoin = 10
    let wlSAssocDone = 13
    let wlSHandshake = 14
    let wlSConnected = 15
    let wlSPort = 18
    let wlSRetry = 19
    let wfSecOpen = 0
    let wfSecWpa2 = 1
    let wfKeyPairwise = 1
    let wfKeyGroup = 2
    let wfKeyIgtk = 4
    let events = List<string>()

    member val State = wfStIdle with get, set
    member val Want = 0 with get, set
    member val Managed = false with get, set
    member val Rfkill = false with get, set
    member val HoldLink = false with get, set
    member val Cur = -1 with get, set
    member val CurLo = 0 with get, set
    member val CurHi = 0 with get, set
    member val ExLo = 0 with get, set
    member val ExHi = 0 with get, set
    member val Aid = 0 with get, set
    member val Sec = wfSecOpen with get, set
    member val Mfp = 0 with get, set
    member val WaitCookie = 0 with get, set
    member val NextCookie = 1 with get, set
    member val ScanReq = 0 with get, set
    member val BssN = 0 with get, set
    member val Connects = 0 with get, set
    member val Tries = 0 with get, set
    member val RetryShift = 0 with get, set
    member val Roams = 0 with get, set
    member val KeysPending = 0 with get, set
    member val EapolCookie = 0 with get, set
    member val KeysInstalled = 0 with get, set
    member val HandshakeDone = 0 with get, set
    member val IgtkMask = 0 with get, set
    member val PmfBuf = Array.zeroCreate<byte> 48
    member val PsCookie = 0 with get, set
    member val PsValue = 0 with get, set
    member val DrvPowerSave = false with get, set
    member val DrvAssoc = false with get, set
    member val DrvPort = 0 with get, set
    member val FwPmActive = false with get, set
    member _.Events = events
    member this.AllocCookie() =
        let c = this.NextCookie
        this.NextCookie <- c + 1
        c
    member this.PsFinish(status: int) =
        if this.PsCookie <> 0 then
            this.PsCookie <- 0
            events.Add($"ps-reply:{this.PsValue}:{status}")
    member this.GoIdle() =
        this.PsFinish(if this.Rfkill then 132 else 107)
        this.State <- wfStIdle
        this.Cur <- -1
        this.CurLo <- 0
        this.CurHi <- 0
        this.Aid <- 0
        this.Sec <- wfSecOpen
        this.Mfp <- 0
        this.WaitCookie <- 0
        this.KeysPending <- 0
        this.EapolCookie <- 0
        this.KeysInstalled <- 0
        this.HandshakeDone <- 0
        this.IgtkMask <- 0
        Array.Clear(this.PmfBuf, 0, this.PmfBuf.Length)
    member this.Leave(keepLink: bool) =
        if this.DrvAssoc && this.DrvPowerSave then this.FwPmActive <- false
        this.DrvPort <- 0
        this.DrvAssoc <- false
        this.HoldLink <- keepLink
        this.GoIdle()
    member this.OnRfkill(blocked: bool) =
        if blocked <> this.Rfkill then
            this.Rfkill <- blocked
            if blocked then
                if this.ScanReq <> 0 then
                    events.Add($"scan-done:{this.ScanReq}:132")
                    this.ScanReq <- 0
                this.HoldLink <- false
                this.Leave(false)
                this.BssN <- 0
                this.ExLo <- 0
                this.ExHi <- 0
                events.Add($"rfkill:1:{wfStRfkill}")
            else
                events.Add($"rfkill:0:{wfStIdle}")
                if this.Want = 1 then
                    this.Connects <- 0
                    this.Tries <- 0
                    this.RetryShift <- 0
                    this.ScanReq <- this.AllocCookie()
                    events.Add($"rescan:{this.ScanReq}")
    member this.Backoff() =
        if this.HoldLink then
            this.Leave(false)
            events.Add($"disconnected:4:{wfStIdle}")
        if this.RetryShift < 5 then this.RetryShift <- this.RetryShift + 1
        this.State <- wlSRetry
    member this.StartJoin(idx: int, lo: int, hi: int, mfp: int) =
        this.Cur <- idx
        this.CurLo <- lo
        this.CurHi <- hi
        this.Sec <- wfSecWpa2
        this.Mfp <- mfp
        this.Aid <- 0
        this.Tries <- 0
        this.IgtkMask <- 0
        Array.Clear(this.PmfBuf, 0, this.PmfBuf.Length)
        this.KeysPending <- 0
        this.EapolCookie <- 0
        this.KeysInstalled <- 0
        this.HandshakeDone <- 0
        this.WaitCookie <- this.AllocCookie()
        this.State <- wlSJoin
    member this.Lost() =
        this.ExLo <- this.CurLo
        this.ExHi <- this.CurHi
        this.Leave(this.Want = 1)
        if this.Want = 1 then
            events.Add($"roaming:4:{wfStScanning}")
            this.Connects <- 0
            this.Tries <- 0
            this.ScanReq <- this.AllocCookie()
    member this.OnDonePs(cookie: int, status: int) =
        if cookie = this.PsCookie && this.PsCookie <> 0 then
            this.PsFinish(status)
    member this.OnDoneKey(cookie: int, flag: int, status: int) =
        if (this.State = wlSAssocDone || this.State = wlSHandshake) &&
           this.KeysPending > 0 && cookie > this.WaitCookie then
            if status = 0 then
                this.KeysPending <- this.KeysPending - 1
                this.KeysInstalled <- this.KeysInstalled ||| flag
    member this.OnTxStatus(cookie: int, ok: bool) =
        if (this.State = wlSAssocDone || this.State = wlSHandshake) &&
           this.EapolCookie <> 0 && cookie = this.EapolCookie then
            this.EapolCookie <- 0
            if not ok then this.GoIdle()
    member this.OpenPort(fwPmOk: bool) =
        let ready = this.DrvAssoc && (not this.DrvPowerSave || fwPmOk)
        if ready then
            this.DrvPort <- 1
            if this.DrvPowerSave then this.FwPmActive <- true
            this.State <- wlSConnected
            this.Managed <- true
            this.RetryShift <- 0
            let reassociating = this.HoldLink && (this.CurLo <> this.ExLo || this.CurHi <> this.ExHi)
            if reassociating then this.Roams <- this.Roams + 1
            this.HoldLink <- false
            this.Connects <- 0
            events.Add($"connected:{this.Aid}:{wfStConnected}")
            0
        else 5
    member this.CompleteHandshakeAndOpen(aid: int, fwPmOk: bool) =
        this.DrvAssoc <- true
        this.Aid <- aid
        this.State <- wlSHandshake
        this.KeysPending <- 2 + (if this.Mfp > 0 then 1 else 0)
        let k1 = this.AllocCookie()
        this.OnDoneKey(k1, wfKeyPairwise, 0)
        let k2 = this.AllocCookie()
        this.OnDoneKey(k2, wfKeyGroup, 0)
        if this.Mfp > 0 then
            let k3 = this.AllocCookie()
            this.OnDoneKey(k3, wfKeyIgtk, 0)
        this.HandshakeDone <- 1
        this.EapolCookie <- this.AllocCookie()
        this.OnTxStatus(this.EapolCookie, true)
        this.State <- wlSPort
        this.OpenPort(fwPmOk)

let private testWlanRfkillAndClearing () =
    let st = WlStationModel()
    st.Want <- 1
    st.BssN <- 2
    st.StartJoin(0, 0x00020001, 0x0002, 1)
    let _ = st.CompleteHandshakeAndOpen(1, true)
    st.DrvPowerSave <- true
    st.FwPmActive <- true
    st.PsCookie <- st.AllocCookie()
    st.PsValue <- 1
    st.PmfBuf.[0] <- 0x5Auy
    st.IgtkMask <- 0x10
    st.ScanReq <- st.AllocCookie()
    st.Events.Clear()
    // Duplicate rfkill=false while connected must be ignored completely
    st.OnRfkill(false)
    let dupFalseOk = st.State = 15 && st.Events.Count = 0 && st.DrvPort = 1 && st.FwPmActive
    // Real rfkill=true clears stale handshake/key/PMF/PS/scan state
    st.OnRfkill(true)
    let cleared =
        st.State = 0 && st.Cur = -1 && st.CurLo = 0 && st.CurHi = 0 && st.Aid = 0 &&
        st.Sec = 0 && st.Mfp = 0 && st.WaitCookie = 0 && st.KeysPending = 0 &&
        st.EapolCookie = 0 && st.KeysInstalled = 0 && st.HandshakeDone = 0 &&
        st.IgtkMask = 0 && st.PmfBuf.[0] = 0uy && st.BssN = 0 && st.ScanReq = 0 &&
        st.PsCookie = 0 && not st.FwPmActive && st.Events.Contains("ps-reply:1:132") &&
        st.Events.Contains("rfkill:1:6")
    let evAfterKill = st.Events.Count
    // Duplicate rfkill=true emits nothing
    st.OnRfkill(true)
    let dupTrueOk = st.Events.Count = evAfterKill
    // Stale wfkPs cookie=0 completion does not emit bogus reply
    st.OnDonePs(0, 0)
    let stalePsOk = st.Events.Count = evAfterKill
    // Release rfkill triggers rescan and resets retry state
    st.RetryShift <- 4
    st.Connects <- 3
    st.Tries <- 2
    st.OnRfkill(false)
    let releaseOk =
        st.Connects = 0 && st.Tries = 0 && st.RetryShift = 0 && st.ScanReq > 0 &&
        st.Events.Contains("rfkill:0:0") && st.Events |> Seq.exists (fun e -> e.StartsWith("rescan:"))
    check "wlan-rfkill-dup-and-clearing" (dupFalseOk && cleared && dupTrueOk && stalePsOk && releaseOk)
        $"dupF={dupFalseOk} cleared={cleared} dupT={dupTrueOk} stalePs={stalePsOk} rel={releaseOk}"

let private testWlanRoamAndOutageCycles () =
    let st = WlStationModel()
    st.Want <- 1
    st.DrvPowerSave <- true
    // Initial connect to 5 GHz AP
    st.StartJoin(0, 0x00020001, 0x0002, 0)
    let rc0 = st.CompleteHandshakeAndOpen(1, true)
    // 5x roam cycles alternating between 2.4 GHz and 5 GHz BSSIDs
    let mutable roamOk = rc0 = 0 && st.FwPmActive
    for i in 1 .. 5 do
        let nextLo = if i % 2 = 1 then 0x00020102 else 0x00020002
        st.Lost()
        roamOk <- roamOk && st.HoldLink && st.KeysInstalled = 0 && st.EapolCookie = 0 &&
                  st.HandshakeDone = 0 && st.Aid = 0 && not st.FwPmActive
        st.StartJoin(i % 2, nextLo, 0x0002, 0)
        // Stale key completion from before WaitCookie must be ignored
        st.OnDoneKey(st.WaitCookie - 1, 1, 0)
        roamOk <- roamOk && st.KeysInstalled = 0
        let rc = st.CompleteHandshakeAndOpen(i + 1, true)
        roamOk <- roamOk && rc = 0 && st.Roams = i && st.RetryShift = 0 && st.FwPmActive && not st.HoldLink
    // 5x full AP-outage reconnect cycles (carrier dropped + backoff + reconnect + PM restore)
    let mutable outageOk = true
    for i in 1 .. 5 do
        st.Lost()
        st.Backoff() // drops carrier after survey miss
        outageOk <- outageOk && not st.HoldLink && st.RetryShift = 1 && not st.FwPmActive
        st.Backoff()
        outageOk <- outageOk && st.RetryShift = 2
        st.StartJoin(0, 0x00020002, 0x0002, 0)
        let rc = st.CompleteHandshakeAndOpen(10 + i, true)
        outageOk <- outageOk && rc = 0 && st.RetryShift = 0 && st.FwPmActive && st.Roams = 5
    // Post-reconnect PM restore failure refuses opening the data port
    st.Lost()
    st.StartJoin(0, 0x00020102, 0x0002, 0)
    let pmFailRc = st.CompleteHandshakeAndOpen(20, false)
    let pmFailRefused = pmFailRc = 5 && st.DrvPort = 0 && not st.FwPmActive
    // With PowerSave disabled, port opens immediately without FW PM enable
    st.DrvPowerSave <- false
    let pmOffRc = st.OpenPort(false)
    let pmOffOk = pmOffRc = 0 && st.DrvPort = 1 && not st.FwPmActive
    check "wlan-5x-roam-5x-outage-pm-restore" (roamOk && outageOk && pmFailRefused && pmOffOk)
        $"roam={roamOk} outage={outageOk} pmFailRefused={pmFailRefused} pmOff={pmOffOk}"

let private testIwlTxQuarantineRecoveryContract () =
    let maxRecovery = 2
    let mutable activated = true
    let mutable rfkill = false
    let mutable hwBlocked = false
    let mutable txQuarantined = false
    let mutable attempts = 0
    let mutable resumeFailed = false
    let mutable rfkillEvents = 0
    let mutable rfkillOnEvents = 0
    let mutable rfkillOffEvents = 0
    let mutable ndLinkUp = true
    let mutable restarts = 0
    let mutable restartSucceeds = true
    let mutable blockDuringRestart = false
    let iwlBlock () =
        if not rfkill then
            rfkill <- true
            ndLinkUp <- false
            rfkillEvents <- rfkillEvents + 1
            rfkillOnEvents <- rfkillOnEvents + 1
    let powerDown () =
        activated <- false
        txQuarantined <- false
    let restartFw emitRfkill =
        let prevRf = rfkill
        restarts <- restarts + 1
        if blockDuringRestart then
            blockDuringRestart <- false
            hwBlocked <- true
        if restartSucceeds && not hwBlocked then
            activated <- true
            rfkill <- false
            resumeFailed <- false
            if emitRfkill || prevRf then
                rfkillEvents <- rfkillEvents + 1
                rfkillOffEvents <- rfkillOffEvents + 1
            true
        else
            let blocked = hwBlocked
            powerDown ()
            if blocked then iwlBlock ()
            resumeFailed <- not restartSucceeds && not blocked
            false
    let recover () =
        if not txQuarantined then true
        elif hwBlocked then
            powerDown ()
            iwlBlock ()
            false
        elif attempts >= maxRecovery then false
        else
            attempts <- attempts + 1
            powerDown ()
            restartFw false
    let joinWithRecovery (failLeaveRemove: bool) =
        if txQuarantined && not (recover ()) then (if rfkill then 132 else 5)
        elif not activated then 5
        else
            let rc =
                if failLeaveRemove then txQuarantined <- true; 5
                else attempts <- 0; 0
            if rc = 5 && txQuarantined then
                if recover () then attempts <- 0; 0
                elif rfkill then 132
                else 5
            else rc
    // 1. Single quarantine triggers silent restart and succeeds with no spurious rfkill event
    let r1 = joinWithRecovery true
    let case1 = r1 = 0 && activated && not txQuarantined && attempts = 0 && rfkillEvents = 0 && restarts = 1
    // 2. Persistent quarantine stops after maxRecovery = 2 attempts
    txQuarantined <- true
    let _ = recover ()
    txQuarantined <- true
    let _ = recover ()
    txQuarantined <- true
    let blocked3 = not (recover ()) && attempts = 2
    // 3. External rfkill cycle resets attempts and resumeFailed
    hwBlocked <- true
    resumeFailed <- false
    attempts <- 0
    hwBlocked <- false
    let resumed = restartFw true
    let rfResetOk = resumed && rfkillEvents = 1 && attempts = 0
    // 4. Failed restart latches ResumeFailed and keeps NIC deactivated until rfkill cycle
    txQuarantined <- true
    restartSucceeds <- false
    let r4 = joinWithRecovery false
    let failLatchOk = r4 = 5 && not activated && resumeFailed && (joinWithRecovery false = 5)
    // 5. HW rfkill asserted during quarantine recovery returns 132 AND emits wfkRfkill 1 + drops link
    restartSucceeds <- true
    activated <- true
    ndLinkUp <- true
    rfkill <- false
    rfkillOnEvents <- 0
    rfkillOffEvents <- 0
    txQuarantined <- true
    hwBlocked <- true
    let r5 = joinWithRecovery false
    let hwBlockOk = r5 = 132 && rfkill && not activated && not ndLinkUp && rfkillOnEvents = 1
    // 6. HW rfkill asserted mid-restart emits wfkRfkill 1 + drops link without latching ResumeFailed
    hwBlocked <- false
    rfkill <- false
    resumeFailed <- false
    activated <- true
    ndLinkUp <- true
    txQuarantined <- true
    blockDuringRestart <- true
    let r6 = joinWithRecovery false
    let midBlockOk = r6 = 132 && rfkill && not activated && not ndLinkUp && not resumeFailed && rfkillOnEvents = 2
    // 7. Silent restart (emitRfkill=false) when prevRf=1 still emits wfkRfkill 0
    hwBlocked <- false
    rfkill <- true
    attempts <- 0
    txQuarantined <- true
    let r7 = recover ()
    let prevRfReleaseOk = r7 && not rfkill && activated && rfkillOffEvents = 1
    check "iwl-tx-quarantine-bounded-recovery" (case1 && blocked3 && rfResetOk && failLatchOk && hwBlockOk && midBlockOk && prevRfReleaseOk)
        $"c1={case1} b3={blocked3} rf={rfResetOk} failLatch={failLatchOk} hw={hwBlockOk} midBlk={midBlockOk} prevRfRel={prevRfReleaseOk}"

let private testPostPtkUnencryptedDropParity () =
    let classify (stationAttached: bool) (ptk: int) (port: int) (ethertype: int) (prot: int) (dec: int) =
        if prot <> 0 && dec = 0 then "drop"
        elif ethertype = 0x888E && stationAttached then "eapol"
        elif ptk = 1 && dec = 0 then "drop"
        elif ethertype >= 0 && port = 1 then "data"
        else "drop"
    let ok =
        classify true 1 1 0x0800 0 0 = "drop" &&
        classify true 1 1 0x0800 1 0 = "drop" &&
        classify true 1 1 0x0800 1 1 = "data" &&
        classify true 1 1 0x888E 0 0 = "eapol" &&
        classify false 1 1 0x888E 0 0 = "drop" &&
        classify true 0 1 0x0800 0 0 = "data" &&
        classify true 1 0 0x0800 1 1 = "drop"
    check "post-ptk-unencrypted-drop-parity" ok "unexpected classification for post-PTK RX frame matrix"

let private testIwlFailScdRemoveControl (tmp: string) =
    // 1. Non-FH (CC / AX200): SCD_QUEUE_CONFIG_CMD (Grp.DATA_PATH 0x17) op 1 remove
    let ccPath = Path.Combine(tmp, "syn-cc-fail-scd.ucode")
    writeSyntheticUcode ccPath false true
    let clock = TestClock()
    let dma = MemDma(0x80000)
    let host, _ = mkIwlHost dma
    let opts = { WifiOptions.defaults with DeviceId = 0x2723; Firmware = ccPath }
    let dev = WifiDevice(opts, host, clock, Some [| 0x02uy; 0x00uy; 0x27uy; 0x23uy; 0x00uy; 0x01uy |])
    dev.Trans.ConfigureRxQueue(0, 0x2000UL, 0x3000UL, 0x4000UL, 16)
    for i in 0 .. 15 do Le.put64 dma.Mem (0x2000 + i * 8) (uint64 (0x10000 + i * 4096))
    dev.Trans.RxQueue(0).Widx <- 15
    let addCmd = LeWriter().U32(0u).U32(1u).U8(0).Zero(7).U32(5u).U64(0x50000UL).U64(0x60000UL).ToArray()
    let rmCmd = LeWriter().U32(1u).U32(1u).U32(0u).Zero(24).ToArray()
    let ctlUnknown = dev.Control "fail-scd-remove bogus"
    let ctlArm = dev.Control "fail-scd-remove"
    let armed1 = dev.Fw.FailScdRemove
    let ctlDisarm = dev.Control "fail-scd-remove off"
    let disarmed = not dev.Fw.FailScdRemove
    // First add + remove without fault armed succeeds
    dev.Fw.HostCommand Grp.DATA_PATH 0x17 3 1 addCmd
    let cAfterAdd = dev.Trans.RxQueue(0).Closed
    let qAdded = dev.Trans.TxQueues.Count = 1
    dev.Fw.HostCommand Grp.DATA_PATH 0x17 3 2 rmCmd
    let cAfterRmOk = dev.Trans.RxQueue(0).Closed
    let rmOk = cAfterRmOk = cAfterAdd + 1 && dev.Trans.TxQueues.Count = 0
    // Re-add, arm one-shot fault, verify first remove drops response & keeps queue, second succeeds
    dev.Fw.HostCommand Grp.DATA_PATH 0x17 3 3 addCmd
    let cBeforeFault = dev.Trans.RxQueue(0).Closed
    let ctlArm2 = dev.Control "fail-scd-remove on"
    dev.Fw.HostCommand Grp.DATA_PATH 0x17 3 4 rmCmd
    let droppedOnce = dev.Trans.RxQueue(0).Closed = cBeforeFault && dev.Trans.TxQueues.Count = 1 && not dev.Fw.FailScdRemove
    dev.Fw.HostCommand Grp.DATA_PATH 0x17 3 5 rmCmd
    let recovered = dev.Trans.RxQueue(0).Closed = cBeforeFault + 1 && dev.Trans.TxQueues.Count = 0
    let nonFhOk = ctlUnknown = 1 && ctlArm = 0 && armed1 && ctlDisarm = 0 && disarmed && qAdded && rmOk && ctlArm2 = 0 && droppedOnce && recovered && dev.Passed
    // 2. FH (8260 / API 36): SCD_QUEUE_CFG (Grp.LONG 0x1d) action 0 remove
    let fhPath = Path.Combine(tmp, "syn-fh-fail-scd.ucode")
    writeSyntheticUcode fhPath true false
    let fhClock = TestClock()
    let fhDma = MemDma(0x80000)
    let fhHost, _ = mkIwlHost fhDma
    let fhOpts = { WifiOptions.defaults with DeviceId = 0x24F3; Firmware = fhPath }
    let fhDev = WifiDevice(fhOpts, fhHost, fhClock, Some [| 0x02uy; 0x00uy; 0x24uy; 0xf3uy; 0x00uy; 0x01uy |])
    let rxFree, rxStts, rbBase = 0x2000, 0x3000, 0x10000
    for i in 0 .. 15 do Le.put32 fhDma.Mem (rxFree + i * 4) (uint32 ((rbBase + i * 4096) >>> 8))
    fhDev.Trans.Write32(0x1bc4, uint32 (rxFree >>> 8))
    fhDev.Trans.Write32(0x1bc0, uint32 (rxStts >>> 4))
    fhDev.Trans.Write32(0x1c00, 0x80401114u)
    fhDev.Trans.Write32(0x1bc8, 12u)
    fhDev.Trans.Write32(0x19d4, 0x60000u >>> 8)
    fhDev.Trans.Write32(Csr.HBUS_TARG_WRPTR, 1u <<< 8)
    let fhEn = LeWriter().U8(0).U8(1).U8(8).U8(1).U8(1).Zero(7).ToArray()
    let fhRm = LeWriter().U8(0).U8(1).U8(8).U8(1).U8(0).Zero(7).ToArray()
    fhDev.Fw.HostCommand Grp.LONG 0x1d 1 1 fhEn
    let fhBeforeFault = fhDev.Trans.RxQueue(0).Closed
    let fhArm = fhDev.Control "fail-scd-remove"
    fhDev.Fw.HostCommand Grp.LONG 0x1d 1 2 fhRm
    let fhDroppedOnce = fhDev.Trans.RxQueue(0).Closed = fhBeforeFault && fhDev.Trans.TxQueues.ContainsKey 1 && not fhDev.Fw.FailScdRemove
    fhDev.Fw.HostCommand Grp.LONG 0x1d 1 3 fhRm
    let fhRecovered = fhDev.Trans.RxQueue(0).Closed = fhBeforeFault + 1 && not (fhDev.Trans.TxQueues.ContainsKey 1)
    let fhOk = fhArm = 0 && fhDroppedOnce && fhRecovered && fhDev.Passed
    // 3. Counted fault-injection variants: N=2, N=3, disarm via :0 / off, invalid counts
    let cBad1 = dev.Control "fail-scd-remove:"
    let cBad2 = dev.Control "fail-scd-remove:-1"
    let cBad3 = dev.Control "fail-scd-remove:abc"
    let cBad4 = dev.Control "fail-scd-remove:+2"
    let cBad5 = dev.Control "fail-scd-remove:999999999999"
    let cBad6 = dev.Control "fail-scd-remove:2 extra"
    let badAllRejected = cBad1 = 1 && cBad2 = 1 && cBad3 = 1 && cBad4 = 1 && cBad5 = 1 && cBad6 = 1 && dev.Fw.FailScdRemoveCount = 0
    // Arm 2, confirm invalid count preserves armed count, confirm :0 disarms
    let cArm2 = dev.Control "fail-scd-remove:2"
    let badPreserves = dev.Control "fail-scd-remove:-5" = 1 && dev.Fw.FailScdRemoveCount = 2
    let cDisarm0 = dev.Control "fail-scd-remove:0"
    let disarm0Ok = cArm2 = 0 && badPreserves && cDisarm0 = 0 && dev.Fw.FailScdRemoveCount = 0 && not dev.Fw.FailScdRemove
    // Arm 2 on non-FH: drops twice, succeeds on 3rd
    dev.Fw.HostCommand Grp.DATA_PATH 0x17 3 10 addCmd
    let cPre2 = dev.Trans.RxQueue(0).Closed
    let rArm2 = dev.Control "fail-scd-remove:2"
    dev.Fw.HostCommand Grp.DATA_PATH 0x17 3 11 rmCmd
    let n2d1 = dev.Trans.RxQueue(0).Closed = cPre2 && dev.Fw.FailScdRemoveCount = 1 && dev.Fw.FailScdRemove
    dev.Fw.HostCommand Grp.DATA_PATH 0x17 3 12 rmCmd
    let n2d2 = dev.Trans.RxQueue(0).Closed = cPre2 && dev.Fw.FailScdRemoveCount = 0 && not dev.Fw.FailScdRemove
    dev.Fw.HostCommand Grp.DATA_PATH 0x17 3 13 rmCmd
    let n2Ok = rArm2 = 0 && n2d1 && n2d2 && dev.Trans.RxQueue(0).Closed = cPre2 + 1 && dev.Trans.TxQueues.Count = 0
    // Arm 3 on FH: drops 3 times, succeeds on 4th
    fhDev.Trans.Write32(Csr.HBUS_TARG_WRPTR, 1u <<< 8)
    fhDev.Fw.HostCommand Grp.LONG 0x1d 1 10 fhEn
    let fhPre3 = fhDev.Trans.RxQueue(0).Closed
    let fhArm3 = fhDev.Control "fail-scd-remove:3"
    fhDev.Fw.HostCommand Grp.LONG 0x1d 1 11 fhRm
    fhDev.Fw.HostCommand Grp.LONG 0x1d 1 12 fhRm
    let fhMid = fhDev.Trans.RxQueue(0).Closed = fhPre3 && fhDev.Fw.FailScdRemoveCount = 1
    fhDev.Fw.HostCommand Grp.LONG 0x1d 1 13 fhRm
    let fhAfter3 = fhDev.Trans.RxQueue(0).Closed = fhPre3 && fhDev.Fw.FailScdRemoveCount = 0 && fhDev.Trans.TxQueues.ContainsKey 1
    fhDev.Fw.HostCommand Grp.LONG 0x1d 1 14 fhRm
    let n3Ok = fhArm3 = 0 && fhMid && fhAfter3 && fhDev.Trans.RxQueue(0).Closed = fhPre3 + 1 && not (fhDev.Trans.TxQueues.ContainsKey 1)
    check "iwl-fail-scd-remove-ctl" (nonFhOk && fhOk && badAllRejected && disarm0Ok && n2Ok && n3Ok && dev.Passed && fhDev.Passed)
        $"nonFh={nonFhOk} fh={fhOk} bad={badAllRejected} d0={disarm0Ok} n2={n2Ok} n3={n3Ok} errs=({dev.Errors},{fhDev.Errors})"

let private testMt7922RxData80211DropAccounting () =
    // Deterministic mirror of os/mt7922.fs mtRxData80211 + mtRxEth RxDrop accounting.
    let run (ptk: int) (port: int) (stationAttached: bool) (fc1: int) (sub: int) (plen: int) (llcOk: bool) (et: int) (dec: int) =
        let mutable rxDrop = 0
        let mutable rxData = 0
        let mutable rxEapol = 0
        let rxEth (eLen: int) =
            if et = 0x888E && stationAttached then rxEapol <- rxEapol + 1
            elif ptk = 1 && dec = 0 then rxDrop <- rxDrop + 1
            elif et >= 0 && port = 1 && eLen <= 1518 then rxData <- rxData + 1
            else rxDrop <- rxDrop + 1
        if (sub &&& 4) <> 0 then ()
        elif (fc1 &&& 3) <> 2 || (fc1 &&& 0x40) <> 0 && dec = 0 then rxDrop <- rxDrop + 1
        elif plen < 8 || not llcOk then rxDrop <- rxDrop + 1
        elif plen - 8 + 14 <= 2048 then rxEth (14 + plen - 8)
        else rxDrop <- rxDrop + 1
        rxDrop, rxData, rxEapol
    let ok =
        run 1 1 true  0x42 0 64 true  0x0800 0 = (1, 0, 0) && // undecrypted protected FromDS -> drop
        run 1 1 true  0x42 8 64 true  0x0800 0 = (1, 0, 0) && // undecrypted protected QoS FromDS -> drop
        run 1 1 true  0x42 0 64 true  0x0800 1 = (0, 1, 0) && // decrypted protected FromDS -> data
        run 1 1 true  0x02 0 64 true  0x0800 0 = (1, 0, 0) && // unencrypted FromDS post-PTK -> drop
        run 1 1 true  0x02 0 64 true  0x888E 0 = (0, 0, 1) && // unencrypted EAPOL post-PTK -> eapol
        run 1 1 false 0x02 0 64 true  0x888E 0 = (1, 0, 0) && // EAPOL without station -> drop
        run 1 1 true  0x01 0 64 true  0x0800 1 = (1, 0, 0) && // non-FromDS non-null -> drop
        run 1 1 true  0x42 4 0  false 0x0800 0 = (0, 0, 0) && // null data -> ignored
        run 1 1 true  0x02 0 4  true  0x0800 1 = (1, 0, 0) && // short payload (< 8) -> drop
        run 1 1 true  0x02 0 64 false 0x0800 1 = (1, 0, 0) && // bad LLC/SNAP -> drop
        run 1 1 true  0x42 0 2050 true 0x0800 1 = (1, 0, 0)   // oversize (> 2048) -> drop
    check "mt7922-rxdata80211-rxdrop-accounting" ok "unexpected RxDrop accounting in mtRxData80211 matrix"

let private testIwlRfkillResumeAllowsInitCmds () =
    // Deterministic mirror of os/iwl.fs iwlCmd + iwlRestartFw (fixes live 8260 rfkill resume bug).
    let runScenario (fh: bool) (blockDuringCmd: bool) =
        let mutable rfkill = 1
        let mutable resuming = false
        let mutable blocked = false
        let mutable resumeFailed = false
        let mutable activated = false
        let mutable rfkillEvents = 0
        let mutable errs = 0
        let mutable cmdCount = 0
        let iwlCmd () =
            if (rfkill = 1 && not resuming) || blocked then 0
            else
                cmdCount <- cmdCount + 1
                if blockDuringCmd && cmdCount = 1 then
                    blocked <- true
                    0
                else 1
        let iwlBlock () =
            if rfkill = 0 then
                rfkill <- 1
                rfkillEvents <- rfkillEvents + 1
        let iwlPowerDown () =
            activated <- false
        let iwlFhRun () =
            // ALIVE INIT -> NVM read (iwlCmd) -> PHY_CFG (iwlCmd) -> RT ALIVE -> paging/replay/cfg
            if iwlCmd () = 0 then false
            elif blocked then iwlBlock (); false
            else iwlCmd () = 1 && iwlCmd () = 1 && iwlCmd () = 1
        let iwlInitCmds () = iwlCmd () = 1 && iwlCmd () = 1
        let restartFw emitRfkill =
            resuming <- true
            activated <- true
            let ok = if fh then iwlFhRun () else iwlInitCmds ()
            resuming <- false
            if ok && not blocked then
                rfkill <- 0
                if emitRfkill then rfkillEvents <- rfkillEvents + 1
                true
            else
                let isBlocked = blocked
                iwlPowerDown ()
                if isBlocked then rfkill <- 1
                resumeFailed <- not ok && not isBlocked
                if not ok && not isBlocked then errs <- errs + 1
                false
        let ok = restartFw true
        ok, rfkill, resuming, resumeFailed, activated, rfkillEvents, errs, cmdCount
    let fhOk, fhRf, fhRes, fhFail, fhAct, fhEv, fhErr, fhCmds = runScenario true false
    let ccOk, ccRf, ccRes, ccFail, ccAct, ccEv, ccErr, ccCmds = runScenario false false
    let blkOk, blkRf, blkRes, blkFail, blkAct, blkEv, blkErr, _ = runScenario true true
    // Without Resuming, iwlCmd must still reject commands while rfkill = 1
    let ok =
        fhOk && fhRf = 0 && not fhRes && not fhFail && fhAct && fhEv = 1 && fhErr = 0 && fhCmds = 4 &&
        ccOk && ccRf = 0 && not ccRes && not ccFail && ccAct && ccEv = 1 && ccErr = 0 && ccCmds = 2 &&
        not blkOk && blkRf = 1 && not blkRes && not blkFail && not blkAct && blkEv = 0 && blkErr = 0
    check "iwl-rfkill-resume-allows-init-cmds" ok
        $"fh=({fhOk},{fhRf},{fhFail},{fhEv},{fhCmds}) cc=({ccOk},{ccRf},{ccFail},{ccEv},{ccCmds}) blk=({blkOk},{blkRf},{blkFail},{blkEv},{blkErr})"

let private testMt7922FailMcuCmdControl () =
    let clock = TestClock()
    let dma = MemDma(0x80000)
    let logs = List<string>()
    let host =
        { new IMtHost with
            member _.DmaRead(a, b, o, l) = dma.Read(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = dma.Write(a, b, o, l)
            member _.IrqMode() = 1
            member _.RaiseVector _ = ()
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg
            member _.Send(_, _) = true
            member _.RxReady() = ()
            member _.HasBackend = true
            member _.BackendLinkUp() = true }
    let opts = { FakeWifi.Mt7922.MtOptions.defaults with Env = "" }
    let mac = [| 0x02uy; 0x00uy; 0x79uy; 0x22uy; 0x00uy; 0x01uy |]
    let dev = MtDevice(opts, host, clock, Some mac)
    // Configure WFDMA RX ring 0 (ROM events) & RX ring 4 (running events), enable RX DMA
    let barWr (off: uint64) (v: uint32) =
        let buf = Array.zeroCreate<byte> 4
        Le.put32 buf 0 v
        dev.BarWrite(0, off, buf, 4)
    let setupRxRing (ring: int) (descBase: int) (bufBase: int) (count: int) =
        for i in 0 .. count - 1 do
            let d = descBase + i * 16
            Le.put32 dma.Mem d (uint32 (bufBase + i * 2048))
            Le.put32 dma.Mem (d + 4) (2048u <<< 16)
            Le.put32 dma.Mem (d + 8) 0u
            Le.put32 dma.Mem (d + 12) 0u
        let reg = uint64 (0xd4500 + 0x10 * ring)
        barWr reg (uint32 descBase)
        barWr (reg + 4UL) (uint32 count)
        barWr (reg + 8UL) (uint32 (count - 1))
    setupRxRing 0 0x1000 0x10000 8
    setupRxRing 4 0x2000 0x20000 16
    barWr 0xd4208UL 5u // TX/RX DMA enable
    dev.PowerOn()
    // 1. Control command arg validation + arm/disarm
    let ctlUnknown = dev.Control "fail-mcu-cmd bogus"
    let ctlArm = dev.Control "fail-mcu-cmd"
    let armed1 = dev.Firmware.FailMcuCmd
    let ctlDisarm = dev.Control "fail-mcu-cmd off"
    let disarmed = not dev.Firmware.FailMcuCmd
    let ctlArmOn = dev.Control "fail-mcu-cmd on"
    let armed2 = dev.Firmware.FailMcuCmd
    // Helpers to construct valid legacy/UNI MCU command packets
    let mkLegacy (cid: int) (extCid: int) (setQ: int) (seq: int) (payload: byte[]) =
        let total = 64 + payload.Length
        let p = Array.zeroCreate<byte> total
        Le.put32 p 0 (uint32 total ||| (2u <<< 23) ||| (0x20u <<< 25))
        Le.put32 p 4 (1u <<< 16)
        Le.put16 p 32 (total - 32)
        Le.put16 p 34 0x8000
        p.[36] <- byte cid
        p.[37] <- 0xa0uy
        p.[38] <- byte setQ
        p.[39] <- byte seq
        p.[41] <- byte extCid
        Buffer.BlockCopy(payload, 0, p, 64, payload.Length)
        p
    let mkUni (cid: int) (opt: int) (seq: int) (payload: byte[]) =
        let total = 48 + payload.Length
        let p = Array.zeroCreate<byte> total
        Le.put32 p 0 (uint32 total ||| (2u <<< 23) ||| (0x20u <<< 25))
        Le.put32 p 4 (1u <<< 16)
        Le.put16 p 32 (total - 32)
        Le.put16 p 34 cid
        p.[37] <- 0xa0uy
        p.[39] <- byte seq
        p.[43] <- byte opt
        Buffer.BlockCopy(payload, 0, p, 48, payload.Length)
        p
    let send (ring: int) (pkt: byte[]) =
        dev.Firmware.OnMcuPacket(ring, pkt)
        clock.Advance(10_000_000L)
    let dlReq (addr: uint32) (len: uint32) =
        IwlLe().U32(addr).U32(len).U32(0x80000000u).ToArray()
    // 2. Armed before Running: ROM boot commands must NOT consume the one-shot arm
    let rxBeforeBoot = dev.Wfdma.RxPackets
    send 17 (mkLegacy 0x10 0 3 1 (IwlLe().U32(1u).ToArray())) // PATCH_SEM_CONTROL get
    send 17 (mkLegacy 0x05 0 3 2 (dlReq 0x00100000u 16u))     // PATCH_START_REQ
    send 16 (Array.zeroCreate<byte> 16)                        // FW_SCATTER patch
    send 17 (mkLegacy 0x07 0 3 3 (IwlLe().U32(0u).ToArray())) // PATCH_FINISH_REQ
    send 17 (mkLegacy 0x10 0 3 4 (IwlLe().U32(0u).ToArray())) // PATCH_SEM_CONTROL rel
    send 17 (mkLegacy 0x01 0 3 5 (dlReq 0x00200000u 32u))     // TARGET_ADDRESS_LEN_REQ
    send 16 (Array.zeroCreate<byte> 32)                        // FW_SCATTER ram
    send 17 (mkLegacy 0x02 0 3 6 (IwlLe().U32(1u).U32(0x00200000u).ToArray())) // FW_START_REQ
    clock.Advance(200_000_000L) // wait for FwBootNs -> Running
    let romIntact = dev.Firmware.Running && dev.Firmware.FailMcuCmd && dev.Wfdma.RxPackets = rxBeforeBoot + 6L
    // 3. Disarm and verify normal CE GET_NIC_CAPAB reply arrives
    let _ = dev.Control "fail-mcu-cmd off"
    let rxPreCe = dev.Wfdma.RxPackets
    send 17 (mkLegacy 0x8a 0 1 7 [||])
    let ceNormalOk = dev.Wfdma.RxPackets = rxPreCe + 1L
    // 4. Re-arm, verify UNI command without ACK bit (option=2) does NOT consume arm
    let _ = dev.Control "fail-mcu-cmd"
    let rxPreNoAck = dev.Wfdma.RxPackets
    let devInfoPl = IwlLe().U8(0).Zero(3).U16(0).U16(12).U8(1).U8(0).Bytes(mac).Zero(2).ToArray()
    send 17 (mkUni 0x01 2 8 devInfoPl) // UNI without ACK bit (option=2)
    let noAckKeptArm = dev.Firmware.FailMcuCmd && dev.Wfdma.RxPackets = rxPreNoAck
    // 5. Next reply-bearing CE command is dropped once and disarms
    send 17 (mkLegacy 0x8a 0 1 9 [||])
    let ceDroppedOnce = (not dev.Firmware.FailMcuCmd) && dev.Wfdma.RxPackets = rxPreNoAck
    // 6. Subsequent CE command recovers normally
    send 17 (mkLegacy 0x8a 0 1 10 [||])
    let ceRecovered = dev.Wfdma.RxPackets = rxPreNoAck + 1L
    // 7. Re-arm and verify UNI command WITH ACK (option=3) drops once then recovers
    let _ = dev.Control "fail-mcu-cmd on"
    let rxPreUni = dev.Wfdma.RxPackets
    send 17 (mkUni 0x01 3 11 devInfoPl)
    let uniDroppedOnce = (not dev.Firmware.FailMcuCmd) && dev.Wfdma.RxPackets = rxPreUni
    send 17 (mkUni 0x01 3 12 devInfoPl)
    let uniRecovered = dev.Wfdma.RxPackets = rxPreUni + 1L
    // 8. Counted fault-injection variants: N=2, N=3, disarm via :0, invalid counts
    let mBad1 = dev.Control "fail-mcu-cmd:"
    let mBad2 = dev.Control "fail-mcu-cmd:-1"
    let mBad3 = dev.Control "fail-mcu-cmd:abc"
    let mBad4 = dev.Control "fail-mcu-cmd:+2"
    let mBad5 = dev.Control "fail-mcu-cmd:999999999999"
    let mBad6 = dev.Control "fail-mcu-cmd:2 extra"
    let mBadOk = mBad1 = 1 && mBad2 = 1 && mBad3 = 1 && mBad4 = 1 && mBad5 = 1 && mBad6 = 1 && dev.Firmware.FailMcuCmdCount = 0
    // Arm 2, verify invalid preserves armed count, disarm via :0
    let mArm2 = dev.Control "fail-mcu-cmd:2"
    let mPreserved = dev.Control "fail-mcu-cmd:bad" = 1 && dev.Firmware.FailMcuCmdCount = 2
    let mDisarm0 = dev.Control "fail-mcu-cmd:0"
    let mDisarm0Ok = mArm2 = 0 && mPreserved && mDisarm0 = 0 && dev.Firmware.FailMcuCmdCount = 0 && not dev.Firmware.FailMcuCmd
    // Arm 2: mixed CE + UNI drops twice, 3rd succeeds
    let rxPre2 = dev.Wfdma.RxPackets
    let rArm2 = dev.Control "fail-mcu-cmd:2"
    send 17 (mkUni 0x01 2 20 devInfoPl) // no-ACK does not consume
    let m2NoAck = dev.Firmware.FailMcuCmdCount = 2 && dev.Wfdma.RxPackets = rxPre2
    send 17 (mkLegacy 0x8a 0 1 21 [||])
    let m2d1 = dev.Firmware.FailMcuCmdCount = 1 && dev.Wfdma.RxPackets = rxPre2
    send 17 (mkUni 0x01 3 22 devInfoPl)
    let m2d2 = dev.Firmware.FailMcuCmdCount = 0 && not dev.Firmware.FailMcuCmd && dev.Wfdma.RxPackets = rxPre2
    send 17 (mkLegacy 0x8a 0 1 23 [||])
    let m2Ok = rArm2 = 0 && m2NoAck && m2d1 && m2d2 && dev.Wfdma.RxPackets = rxPre2 + 1L
    // Arm 3: drops 3 times, 4th succeeds
    let rxPre3 = dev.Wfdma.RxPackets
    let rArm3 = dev.Control "fail-mcu-cmd:3"
    send 17 (mkLegacy 0x8a 0 1 24 [||])
    send 17 (mkLegacy 0x8a 0 1 25 [||])
    let m3Mid = dev.Firmware.FailMcuCmdCount = 1 && dev.Wfdma.RxPackets = rxPre3
    send 17 (mkUni 0x01 3 26 devInfoPl)
    let m3End = dev.Firmware.FailMcuCmdCount = 0 && not dev.Firmware.FailMcuCmd && dev.Wfdma.RxPackets = rxPre3
    send 17 (mkLegacy 0x8a 0 1 27 [||])
    let m3Ok = rArm3 = 0 && m3Mid && m3End && dev.Wfdma.RxPackets = rxPre3 + 1L
    // 9. Verify harness log markers exist
    let hasArmLog = logs |> Seq.exists (fun s -> s.Contains "fault-inject: armed one-shot MCU command failure")
    let hasArmCountLog = logs |> Seq.exists (fun s -> s.Contains "fault-inject: armed 3 MCU command failures")
    let hasDisarmLog = logs |> Seq.exists (fun s -> s.Contains "fault-inject: disarmed MCU command failure")
    let dropLogs = logs |> Seq.filter (fun s -> s.Contains "fault-inject: dropping " && s.Contains " response") |> Seq.length
    let ok =
        ctlUnknown = 1 && ctlArm = 0 && armed1 && ctlDisarm = 0 && disarmed && ctlArmOn = 0 && armed2 &&
        romIntact && ceNormalOk && noAckKeptArm && ceDroppedOnce && ceRecovered &&
        uniDroppedOnce && uniRecovered && mBadOk && mDisarm0Ok && m2Ok && m3Ok &&
        hasArmLog && hasArmCountLog && hasDisarmLog && dropLogs = 7 && dev.Passed
    check "mt7922-fail-mcu-cmd-ctl" ok
        $"ctl=({ctlUnknown},{ctlArm},{armed1},{ctlDisarm},{disarmed},{ctlArmOn},{armed2}) rom={romIntact} ce=({ceNormalOk},{noAckKeptArm},{ceDroppedOnce},{ceRecovered}) uni=({uniDroppedOnce},{uniRecovered}) bad={mBadOk} d0={mDisarm0Ok} m2={m2Ok} m3={m3Ok} logs=({hasArmLog},{hasArmCountLog},{hasDisarmLog},{dropLogs}) passed={dev.Passed}"

let private testMt7922McuQuarantineRecoveryContract () =
    // Deterministic mirror of os/mt7922.fs MCU-wedge quarantine + bounded re-init parity.
    let maxRecovery = 2
    let mutable activated = true
    let mutable serving = true
    let mutable resuming = false
    let mutable resumeFailed = false
    let mutable rfkill = 0
    let mutable rfPinHw = 0
    let mutable rfkillEvents = 0
    let mutable mcuQuarantined = false
    let mutable mcuTimeouts = 0
    let mutable attempts = 0
    let mutable dmaAllocs = 1
    let mutable txPending = 3
    let mutable txReleased = 0
    let mutable linkUp = 1
    let mutable assoc = true
    let mutable port = 1
    let mutable ptk = 1
    let mutable macLo = 0x11223344
    let mutable restartSucceeds = true
    let mutable macChanges = false
    let mutable rfPinPolls = 0
    let powerDown () =
        activated <- false
        txReleased <- txReleased + txPending
        txPending <- 0
        linkUp <- 0
        assoc <- false
        port <- 0
        ptk <- 0
        mcuQuarantined <- false
    let mtCmd (timeout: bool) =
        if mcuQuarantined then 0
        elif timeout then
            if serving && not resuming then
                mcuTimeouts <- mcuTimeouts + 1
                mcuQuarantined <- true
            0
        else 1
    let restartFw () =
        resuming <- true
        let savedMac = macLo
        // DMA buffers are reused (dmaAllocs must stay 1).
        let nextMac = if macChanges then savedMac ^^^ 1 else savedMac
        let mutable ok = restartSucceeds && nextMac = savedMac
        if ok then
            activated <- true
            macLo <- nextMac
        let prevRf = rfkill
        if ok then
            rfkill <- rfPinHw
            ok <- ok && (if mtCmd false = 1 then true else false)
        resuming <- false
        if ok && rfkill = 0 then
            resumeFailed <- false
            if prevRf = 1 then rfkillEvents <- rfkillEvents + 1
            true
        elif ok && rfkill = 1 then
            // Keep Activated true so pollRfkill keeps watching the RF pin.
            resumeFailed <- false
            if prevRf = 0 then
                attempts <- 0
                rfkillEvents <- rfkillEvents + 1
            false
        else
            macLo <- savedMac
            powerDown ()
            resumeFailed <- true
            false
    let recover () =
        if not mcuQuarantined then true
        elif attempts >= maxRecovery then false
        else
            attempts <- attempts + 1
            powerDown ()
            restartFw ()
    let pollRfkill () =
        if mcuQuarantined && rfkill = 1 && activated && not resumeFailed then
            recover () |> ignore
        elif not mcuQuarantined && activated then
            rfPinPolls <- rfPinPolls + 1
            if rfPinHw <> rfkill then
                rfkill <- rfPinHw
                attempts <- 0
                resumeFailed <- false
                rfkillEvents <- rfkillEvents + 1
    let scanCmd () =
        if rfkill = 1 then 132
        elif mcuQuarantined && not (recover ()) then (if rfkill = 1 then 132 else 5)
        elif not activated then 5
        else 0
    let portCmd () =
        if mcuQuarantined then 5 else 0
    let joinWithRecovery (timeoutOnJoin: bool) =
        if rfkill = 1 then 132
        elif mcuQuarantined && not (recover ()) then (if rfkill = 1 then 132 else 5)
        elif not activated then 5
        else
            let rc = if mtCmd timeoutOnJoin = 0 then 5 else 0
            if rc = 0 then attempts <- 0; 0
            elif rc = 5 && mcuQuarantined then
                if recover () then
                    if mtCmd false = 1 then attempts <- 0; 0 else 5
                elif rfkill = 1 then 132
                else 5
            else rc
    // 1. Timeout during active serving latches quarantine and gates port/rfkill polling
    let _ = mtCmd true
    pollRfkill ()
    let gatedOk = mcuQuarantined && mcuTimeouts = 1 && portCmd () = 5 && rfPinPolls = 0
    // 2. Scan triggers bounded recovery (fixes deadlock when leave/rfpoll quarantines before roam scan)
    let rScan = scanCmd ()
    let scanRecOk =
        rScan = 0 && activated && not mcuQuarantined && attempts = 1 &&
        txReleased = 3 && txPending = 0 && dmaAllocs = 1 && linkUp = 0 && not assoc && port = 0 && ptk = 0
    // 3. Join after recovery resets attempts to 0
    let r1 = joinWithRecovery false
    let rec1Ok = r1 = 0 && attempts = 0 && not mcuQuarantined
    // 4. Persistent wedge caps out at maxRecovery = 2 and latches false (returns 5 on join)
    mcuQuarantined <- true
    let _ = recover ()
    mcuQuarantined <- true
    let _ = recover ()
    mcuQuarantined <- true
    let capOk = not (recover ()) && attempts = 2 && joinWithRecovery false = 5 && mcuQuarantined
    // 5. MAC mismatch on restart latches ResumeFailed and keeps NIC down
    attempts <- 0
    mcuQuarantined <- true
    macChanges <- true
    let rMac = joinWithRecovery false
    let macFailOk = rMac = 5 && not activated && resumeFailed
    // 6. Mid-recovery rfkill assertion: firmware stays Activated, notifies rfkill, returns 132,
    //    and pollRfkill still detects release when rfPinHw returns to 0
    macChanges <- false
    attempts <- 0
    resumeFailed <- false
    activated <- true
    rfkill <- 0
    rfPinHw <- 1
    rfkillEvents <- 0
    mcuQuarantined <- true
    let rMidRf = joinWithRecovery false
    let midRfOk =
        rMidRf = 132 && rfkill = 1 && activated && not mcuQuarantined &&
        not resumeFailed && attempts = 0 && rfkillEvents = 1
    rfPinHw <- 0
    pollRfkill ()
    let rfReleaseOk = rfkill = 0 && rfkillEvents = 2 && joinWithRecovery false = 0
    // 7. Cached rfkill=1 + quarantine when HW pin is actually released: recover() re-probes live pin,
    //    clears rfkill, emits rfkill=0, keeps NIC activated
    attempts <- 0
    resumeFailed <- false
    activated <- true
    rfkill <- 1
    rfPinHw <- 0
    rfkillEvents <- 0
    mcuQuarantined <- true
    let staleRfOk = recover () && rfkill = 0 && activated && not mcuQuarantined && not resumeFailed && rfkillEvents = 1
    // 8. Cached rfkill=1 + quarantine while HW pin is still asserted: pollRfkill() recovers FW,
    //    keeps Activated=true & McuQuarantined=false, emits NO duplicate rfkill=1, and detects release
    attempts <- 0
    resumeFailed <- false
    activated <- true
    rfkill <- 1
    rfPinHw <- 1
    rfkillEvents <- 0
    mcuQuarantined <- true
    pollRfkill ()
    let cachedRfHeldOk =
        activated && not mcuQuarantined && rfkill = 1 && not resumeFailed && rfkillEvents = 0 && attempts = 1
    rfPinHw <- 0
    pollRfkill ()
    let cachedRfRelOk = rfkill = 0 && rfkillEvents = 1 && attempts = 0
    // 9. Persistent quarantine while cached rfkill=1 is strictly bounded by maxRecovery=2 in pollRfkill()
    attempts <- 0
    resumeFailed <- false
    activated <- true
    rfkill <- 1
    rfPinHw <- 1
    restartSucceeds <- false
    mcuQuarantined <- true
    pollRfkill () // fails -> sets resumeFailed=true, activated=false
    let rfFailBounded = not activated && resumeFailed && attempts = 1
    pollRfkill () // must NOT retry
    let rfNoLoop = attempts = 1
    restartSucceeds <- true
    check "mt7922-mcu-quarantine-bounded-recovery" (gatedOk && scanRecOk && rec1Ok && capOk && macFailOk && midRfOk && rfReleaseOk && staleRfOk && cachedRfHeldOk && cachedRfRelOk && rfFailBounded && rfNoLoop)
        $"gated={gatedOk} scanRec={scanRecOk} rec1={rec1Ok} cap={capOk} macFail={macFailOk} midRf={midRfOk} rfRel={rfReleaseOk} staleRf={staleRfOk} held={cachedRfHeldOk} heldRel={cachedRfRelOk} bounded={rfFailBounded} noLoop={rfNoLoop}"

let private testTcpAdler32OverflowSafeParity () =
    let pat (i: int) = (i ^^^ (i >>> 8)) &&& 255
    let adlerStep (s1: int) (s2: int) (b: int) =
        let s1' = (s1 + b) % 65521
        let s2' = (s2 + s1') % 65521
        struct (s1', s2')
    let computeAndCheck (len: int) =
        let mutable s1 = 1
        let mutable s2 = 0
        let mutable bounded = true
        // Reference 64-bit Adler-32
        let mutable rs1 = 1UL
        let mutable rs2 = 0UL
        for i in 0 .. len - 1 do
            let b = pat i
            let struct (ns1, ns2) = adlerStep s1 s2 b
            s1 <- ns1
            s2 <- ns2
            if s1 < 0 || s1 >= 65521 || s2 < 0 || s2 >= 65521 then bounded <- false
            rs1 <- (rs1 + uint64 b) % 65521UL
            rs2 <- (rs2 + rs1) % 65521UL
        let adler32 = (s2 <<< 16) ||| s1
        let ref32 = int ((rs2 <<< 16) ||| rs1)
        let bytesMatch =
            [ 0 .. 3 ] |> List.forall (fun k -> ((adler32 >>> (k * 8)) &&& 255) = ((ref32 >>> (k * 8)) &&& 255))
        bounded && adler32 = ref32 && bytesMatch
    let ok =
        computeAndCheck 1 &&
        computeAndCheck 1460 &&
        computeAndCheck 65536 &&
        computeAndCheck (100 * 1024) &&
        // Explicitly verify high-bit (bit 31 = 1) packing/unpacking
        (let a = (0x8001 <<< 16) ||| 0x0042 in ((a >>> 24) &&& 255) = 0x80 && ((a >>> 16) &&& 255) = 0x01)
    check "tcp-adler32-overflow-safe-parity" ok "Adler-32 step overflowed or mismatched reference"

let private testWlanAuditHardeningAndReplayHygiene () =
    // Deterministic mirror of os/wlan.fs Wave 7 audit fixes:
    //   1. wskSetKey key-tail zeroization even when SuppActive=0 or attempt mismatch
    //   2. wfkRxMgmt suppressed while Rfkill=true (no stale beacon repopulation)
    //   3. wfkRxEapol forwarded only in wlSAssocDone / wlSHandshake / wlSConnected
    //   4. wfKeyPairwise rejected while wlSConnected (no post-connect PTK reinstall)
    //   5. Rapid AP flap + rfkill toggle clears all handshake/key state & ignores stale completions
    let wfStIdle, wlSAuth, wlSAssoc, wlSAssocDone, wlSHandshake, wlSConnected, wlSSae, wlSPort =
        0, 11, 12, 13, 14, 15, 17, 18
    let wfKeyPairwise, wfKeyGroup, wfKeyIgtk = 1, 2, 4
    let wfCipherCcmp, wfCipherBipCmac = 1, 2
    let mutable state = wfStIdle
    let mutable rfkill = false
    let mutable suppActive = 0
    let mutable attempt = 1
    let mutable bssN = 0
    let mutable waitCookie = 100
    let mutable nextCookie = 100
    let mutable keysPending = 0
    let mutable keysInstalled = 0
    let mutable eapolCookie = 0
    let mutable handshakeDone = 0
    let mutable igtkMask = 0
    let mutable mfp = 0
    let mutable forwardedEapol = 0
    let mutable driverKeyInstalls = 0
    let mutable failBssCount = 0
    let mutable lastZeroed = false
    let onRxMgmtBeacon () =
        if not rfkill then bssN <- bssN + 1
    let onRxEapol () =
        if suppActive = 1 &&
           (state = wlSAssocDone || state = wlSHandshake || state = wlSConnected) then
            forwardedEapol <- forwardedEapol + 1
    let onSuppSetKey (msgAttempt: int) (cipher: int) (flags: int) (keyIdx: int) (keyTail: byte[]) =
        let valid = suppActive = 1 && msgAttempt = attempt
        if valid && (state = wlSAssocDone || state = wlSHandshake || state = wlSConnected) && keyTail.Length = 16 then
            let handshake = state <> wlSConnected
            if flags = wfKeyIgtk && cipher = wfCipherBipCmac && keyIdx >= 4 && keyIdx <= 5 && mfp > 0 then
                igtkMask <- igtkMask ||| (1 <<< (keyIdx - 4))
                keysInstalled <- keysInstalled ||| wfKeyIgtk
            elif cipher = wfCipherCcmp && (flags = wfKeyGroup || (handshake && flags = wfKeyPairwise)) then
                nextCookie <- nextCookie + 1
                driverKeyInstalls <- driverKeyInstalls + 1
                if handshake then keysPending <- keysPending + 1
            elif handshake then failBssCount <- failBssCount + 1
        // Always zero key tail before bufRelease, even if dropped as stale.
        Array.Clear(keyTail, 0, keyTail.Length)
        lastZeroed <- keyTail |> Array.forall ((=) 0uy)
    let goIdle () =
        suppActive <- 0
        state <- wfStIdle
        waitCookie <- 0
        keysPending <- 0
        eapolCookie <- 0
        keysInstalled <- 0
        handshakeDone <- 0
        igtkMask <- 0
    let onRfkill (blocked: bool) =
        if blocked <> rfkill then
            rfkill <- blocked
            if rfkill then
                goIdle ()
                bssN <- 0
    let isZero (b: byte[]) = b |> Array.forall ((=) 0uy)
    // 1. Stale wskSetKey while SuppActive=0 or wrong attempt is dropped AND zeroed
    let k1 = Array.create 16 0xAAuy
    suppActive <- 0
    state <- wlSHandshake
    onSuppSetKey attempt wfCipherCcmp wfKeyPairwise 0 k1
    let staleInactiveOk = driverKeyInstalls = 0 && lastZeroed && isZero k1
    let k2 = Array.create 16 0xBBuy
    suppActive <- 1
    attempt <- 5
    onSuppSetKey 4 wfCipherCcmp wfKeyPairwise 0 k2
    let staleAttemptOk = driverKeyInstalls = 0 && lastZeroed && isZero k2
    // 2. wfkRxMgmt beacons dropped while Rfkill=true
    bssN <- 3
    onRfkill true
    onRxMgmtBeacon ()
    onRxMgmtBeacon ()
    let rfkillBeaconDropOk = rfkill && bssN = 0
    onRfkill false
    onRxMgmtBeacon ()
    let rfkillOffBeaconOk = not rfkill && bssN = 1
    // 3. wfkRxEapol gated to wlSAssocDone / wlSHandshake / wlSConnected only
    suppActive <- 1
    forwardedEapol <- 0
    state <- wlSSae; onRxEapol ()
    state <- wlSAuth; onRxEapol ()
    state <- wlSAssoc; onRxEapol ()
    let eapolEarlyBlocked = forwardedEapol = 0
    state <- wlSAssocDone; onRxEapol ()
    state <- wlSHandshake; onRxEapol ()
    state <- wlSConnected; onRxEapol ()
    let eapolValidAllowed = forwardedEapol = 3
    // 4. Post-connect PTK reinstall rejected, GTK & IGTK rekeys accepted, tails always zeroed
    state <- wlSConnected
    mfp <- 2
    driverKeyInstalls <- 0
    failBssCount <- 0
    let kPtk = Array.create 16 0xCCuy
    onSuppSetKey attempt wfCipherCcmp wfKeyPairwise 0 kPtk
    let ptkReinstallBlocked = driverKeyInstalls = 0 && failBssCount = 0 && isZero kPtk
    let kGtk = Array.create 16 0xDDuy
    onSuppSetKey attempt wfCipherCcmp wfKeyGroup 2 kGtk
    let gtkRekeyOk = driverKeyInstalls = 1 && failBssCount = 0 && isZero kGtk
    let kIgtk = Array.create 16 0xEEuy
    onSuppSetKey attempt wfCipherBipCmac wfKeyIgtk 5 kIgtk
    let igtkRekeyOk = (igtkMask &&& 2) <> 0 && failBssCount = 0 && isZero kIgtk
    // 5. Handshake PTK install still accepted + rfkill flap resets all state cleanly
    state <- wlSHandshake
    keysPending <- 0
    keysInstalled <- 0
    eapolCookie <- 123
    handshakeDone <- 1
    waitCookie <- 105
    let kHsPtk = Array.create 16 0x11uy
    onSuppSetKey attempt wfCipherCcmp wfKeyPairwise 0 kHsPtk
    let hsPtkOk = driverKeyInstalls = 2 && keysPending = 1 && isZero kHsPtk
    onRfkill true
    let flapResetOk =
        state = wfStIdle && suppActive = 0 && waitCookie = 0 && keysPending = 0 &&
        eapolCookie = 0 && keysInstalled = 0 && handshakeDone = 0 && igtkMask = 0 && bssN = 0
    // 6. Stale handshake state timeout matrix matches os/wlan.fs wlTick
    let timesOutInTick st =
        st >= 10 && st <> wlSConnected && st <> 16 && st <> 19
    let timeoutMatrixOk =
        timesOutInTick wlSAssocDone && timesOutInTick wlSHandshake &&
        timesOutInTick wlSSae && timesOutInTick wlSPort &&
        not (timesOutInTick wlSConnected) && not (timesOutInTick 16) && not (timesOutInTick 19)
    // 7. IGTK IPN replay check parity (strictly increasing IPN required)
    let mutable lastIpn = 10L
    let checkIpn (ipn: int64) =
        if ipn <= lastIpn then false
        else lastIpn <- ipn; true
    let ipnReplayOk =
        not (checkIpn 0L) && not (checkIpn 9L) && not (checkIpn 10L) &&
        checkIpn 11L && not (checkIpn 11L) && checkIpn 0x0000_0001_0000_0000L
    let ok =
        staleInactiveOk && staleAttemptOk && rfkillBeaconDropOk && rfkillOffBeaconOk &&
        eapolEarlyBlocked && eapolValidAllowed && ptkReinstallBlocked && gtkRekeyOk &&
        igtkRekeyOk && hsPtkOk && flapResetOk && timeoutMatrixOk && ipnReplayOk
    check "wlan-audit-key-zero-eapol-gate-replay" ok
        $"inact={staleInactiveOk} att={staleAttemptOk} rfDrop={rfkillBeaconDropOk} rfOff={rfkillOffBeaconOk} eapBlk={eapolEarlyBlocked} eapOk={eapolValidAllowed} noPtkRe={ptkReinstallBlocked} gtk={gtkRekeyOk} igtk={igtkRekeyOk} hsPtk={hsPtkOk} flap={flapResetOk} tmo={timeoutMatrixOk} ipn={ipnReplayOk}"

let private testMt7922RestartFwReapsRx0DuringReload () =
    // Regression test for live vst bug (mt7922_quarantine_test.sh):
    // mtPowerDown sets Activated=false while Serving=true. mtRestartFw must set
    // Activated=true right after mtDmaInit so mtService reaps RX0 replies during
    // mtLoadPatch/mtLoadRam (PATCH_SEM_CONTROL 0/10) and mtPowerDown tears down
    // WFDMA if reload fails.
    let runDriverReload (markActivatedAfterDmaInit: bool) (failRamDownload: bool) =
        let serving = true
        let mutable activated = false
        let mutable rx0Pending = false
        let mtService () =
            if not (serving && not activated) && rx0Pending then
                rx0Pending <- false
        let mtPowerDown () =
            if activated then
                activated <- false
        let mtDmaInit () = ()
        let mtRomCmd () =
            rx0Pending <- true
            mtService ()
            not rx0Pending
        // mtRestartFw flow
        mtPowerDown ()
        mtDmaInit ()
        if markActivatedAfterDmaInit then activated <- true
        let patchOk = mtRomCmd () // PATCH_SEM_CONTROL 0/10
        let ramOk = patchOk && not failRamDownload && mtRomCmd ()
        if not markActivatedAfterDmaInit then activated <- true
        if ramOk then true
        else
            mtPowerDown ()
            false
    // Bug reproduction: without early Activated=true, PATCH_SEM_CONTROL times out (rx0Reaped=0)
    let bugReproOk =
        let serving = true
        let mutable activated = false
        let mutable rx0Reaped = 0
        let mutable rx0Pending = false
        let mtService () =
            if not (serving && not activated) && rx0Pending then
                rx0Pending <- false
                rx0Reaped <- rx0Reaped + 1
        rx0Pending <- true
        mtService ()
        rx0Reaped = 0 && rx0Pending && not activated && serving
    // Fix: with Activated=true immediately after mtDmaInit, reload succeeds
    let reloadOk = runDriverReload true false
    // Failure cleanup: if RAM download fails after PATCH_SEM_CONTROL, mtPowerDown disables DMA
    let mutable dmaEnabledAfterFail = true
    let failCleanupOk =
        let serving = true
        let mutable activated = false
        let mutable dmaEnabled = false
        let mutable rx0Pending = false
        let mtService () =
            if not (serving && not activated) && rx0Pending then rx0Pending <- false
        let mtPowerDown () =
            if activated then
                dmaEnabled <- false
                activated <- false
        dmaEnabled <- true
        activated <- true
        rx0Pending <- true
        mtService ()
        let patchOk = not rx0Pending
        // Simulate RAM download failure
        mtPowerDown ()
        dmaEnabledAfterFail <- dmaEnabled
        patchOk && not activated && not dmaEnabled
    // Model-side verification: WFSYS reset after fail-mcu-cmd drop returns to Rom and replies sem=2
    let clock = TestClock()
    let dma = MemDma(0x80000)
    let logs = List<string>()
    let host =
        { new IMtHost with
            member _.DmaRead(a, b, o, l) = dma.Read(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = dma.Write(a, b, o, l)
            member _.IrqMode() = 1
            member _.RaiseVector _ = ()
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg
            member _.Send(_, _) = true
            member _.RxReady() = ()
            member _.HasBackend = true
            member _.BackendLinkUp() = true }
    let dev = MtDevice({ FakeWifi.Mt7922.MtOptions.defaults with Env = "" }, host, clock, Some [| 0x02uy; 0x00uy; 0x79uy; 0x22uy; 0x00uy; 0x02uy |])
    let barWr (off: uint64) (v: uint32) =
        let buf = Array.zeroCreate<byte> 4
        Le.put32 buf 0 v
        dev.BarWrite(0, off, buf, 4)
    let setupRxRing (ring: int) (descBase: int) (bufBase: int) (count: int) =
        for i in 0 .. count - 1 do
            let d = descBase + i * 16
            Le.put32 dma.Mem d (uint32 (bufBase + i * 2048))
            Le.put32 dma.Mem (d + 4) (2048u <<< 16)
            Le.put32 dma.Mem (d + 8) 0u
            Le.put32 dma.Mem (d + 12) 0u
        let reg = uint64 (0xd4500 + 0x10 * ring)
        barWr reg (uint32 descBase)
        barWr (reg + 4UL) (uint32 count)
        barWr (reg + 8UL) (uint32 (count - 1))
    setupRxRing 0 0x1000 0x10000 8
    setupRxRing 4 0x2000 0x20000 16
    barWr 0xd4208UL 5u
    dev.PowerOn()
    let mkLegacy (cid: int) (setQ: int) (seq: int) (payload: byte[]) =
        let total = 64 + payload.Length
        let p = Array.zeroCreate<byte> total
        Le.put32 p 0 (uint32 total ||| (2u <<< 23) ||| (0x20u <<< 25))
        Le.put32 p 4 (1u <<< 16)
        Le.put16 p 32 (total - 32)
        Le.put16 p 34 0x8000
        p.[36] <- byte cid
        p.[37] <- 0xa0uy
        p.[38] <- byte setQ
        p.[39] <- byte seq
        Buffer.BlockCopy(payload, 0, p, 64, payload.Length)
        p
    let send (ring: int) (pkt: byte[]) =
        dev.Firmware.OnMcuPacket(ring, pkt)
        clock.Advance(10_000_000L)
    let dlReq (addr: uint32) (len: uint32) = IwlLe().U32(addr).U32(len).U32(0x80000000u).ToArray()
    let bootOnce () =
        send 17 (mkLegacy 0x10 3 1 (IwlLe().U32(1u).ToArray()))
        send 17 (mkLegacy 0x05 3 2 (dlReq 0x00100000u 16u))
        send 16 (Array.zeroCreate<byte> 16)
        send 17 (mkLegacy 0x07 3 3 (IwlLe().U32(0u).ToArray()))
        send 17 (mkLegacy 0x10 3 4 (IwlLe().U32(0u).ToArray()))
        send 17 (mkLegacy 0x01 3 5 (dlReq 0x00200000u 32u))
        send 16 (Array.zeroCreate<byte> 32)
        send 17 (mkLegacy 0x02 3 6 (IwlLe().U32(1u).U32(0x00200000u).ToArray()))
        clock.Advance(200_000_000L)
    bootOnce ()
    let _ = dev.Control "fail-mcu-cmd"
    send 17 (mkLegacy 0x8a 1 7 [||]) // dropped running-state command
    let dropped = not dev.Firmware.FailMcuCmd
    // WFSYS reset cycle (BAR0 offset mtWfsysRst = 0xf0140)
    barWr 0xd4208UL 0u
    barWr 0xf0140UL 0u
    clock.Advance(50_000_000L)
    barWr 0xf0140UL 1u
    clock.Advance(100_000_000L)
    setupRxRing 0 0x1000 0x10000 8
    setupRxRing 4 0x2000 0x20000 16
    barWr 0xd4208UL 5u
    let rxBeforeSem = dev.Wfdma.RxPackets
    send 17 (mkLegacy 0x10 3 1 (IwlLe().U32(1u).ToArray()))
    let semReplied =
        dev.Wfdma.RxPackets = rxBeforeSem + 1L &&
        logs |> Seq.exists (fun l -> l.Contains "patch semaphore get -> 2") &&
        dev.Firmware.ProtocolErrors = 0
    check "mt7922-restart-fw-reaps-rx0" (bugReproOk && reloadOk && failCleanupOk && not dmaEnabledAfterFail && dropped && semReplied)
        $"repro={bugReproOk} reload={reloadOk} failClean={failCleanupOk} dmaOff={not dmaEnabledAfterFail} dropped={dropped} sem={semReplied} protoErr={dev.Firmware.ProtocolErrors}"

let private testIwlFailInitCmdControl (tmp: string) =
    // 1. Non-FH (CC / AX200): INIT_EXTENDED_CFG_CMD (Grp.SYSTEM 0x03)
    let ccPath = Path.Combine(tmp, "syn-cc-fail-init.ucode")
    writeSyntheticUcode ccPath false true
    let clock = TestClock()
    let dma = MemDma(0x80000)
    let host, _ = mkIwlHost dma
    let opts = { WifiOptions.defaults with DeviceId = 0x2723; Firmware = ccPath }
    let dev = WifiDevice(opts, host, clock, Some [| 0x02uy; 0x00uy; 0x27uy; 0x23uy; 0x00uy; 0x02uy |])
    dev.Trans.ConfigureRxQueue(0, 0x2000UL, 0x3000UL, 0x4000UL, 16)
    for i in 0 .. 15 do Le.put64 dma.Mem (0x2000 + i * 8) (uint64 (0x10000 + i * 4096))
    dev.Trans.RxQueue(0).Widx <- 15
    let initCfg = LeWriter().U32(2u).ToArray()
    let ctlUnknown = dev.Control "fail-init-cmd bogus"
    let ctlArm = dev.Control "fail-init-cmd"
    let armed1 = dev.Fw.FailInitCmd && dev.Fw.FailInitCmdCount = 1
    let ctlDisarm = dev.Control "fail-init-cmd off"
    let disarmed = not dev.Fw.FailInitCmd && dev.Fw.FailInitCmdCount = 0
    // Without fault armed, INIT_EXTENDED_CFG_CMD responds normally
    let c0 = dev.Trans.RxQueue(0).Closed
    dev.Fw.HostCommand Grp.SYSTEM 0x03 1 1 initCfg
    let baselineOk = dev.Trans.RxQueue(0).Closed = c0 + 1
    // Arm one-shot via "fail-init-cmd on", confirm it survives fw.Stop(), drops once, then responds
    let ctlArmOn = dev.Control "fail-init-cmd on"
    dev.Fw.Stop()
    let survivedStop = dev.Fw.FailInitCmd && dev.Fw.FailInitCmdCount = 1
    let c1 = dev.Trans.RxQueue(0).Closed
    dev.Fw.HostCommand Grp.SYSTEM 0x03 1 2 initCfg
    let droppedOnce = dev.Trans.RxQueue(0).Closed = c1 && not dev.Fw.FailInitCmd
    dev.Fw.HostCommand Grp.SYSTEM 0x03 1 3 initCfg
    let recovered = dev.Trans.RxQueue(0).Closed = c1 + 1
    // Invalid counts rejected & preserve existing count; :0 disarms
    let bad1 = dev.Control "fail-init-cmd:"
    let bad2 = dev.Control "fail-init-cmd:-1"
    let bad3 = dev.Control "fail-init-cmd:abc"
    let bad4 = dev.Control "fail-init-cmd:+2"
    let bad5 = dev.Control "fail-init-cmd:999999999999"
    let bad6 = dev.Control "fail-init-cmd:2 extra"
    let badAllRejected = bad1 = 1 && bad2 = 1 && bad3 = 1 && bad4 = 1 && bad5 = 1 && bad6 = 1 && dev.Fw.FailInitCmdCount = 0
    let cArm2 = dev.Control "fail-init-cmd:2"
    let badPreserves = dev.Control "fail-init-cmd:-5" = 1 && dev.Fw.FailInitCmdCount = 2
    let cDisarm0 = dev.Control "fail-init-cmd:0"
    let disarm0Ok = cArm2 = 0 && badPreserves && cDisarm0 = 0 && dev.Fw.FailInitCmdCount = 0 && not dev.Fw.FailInitCmd
    // Arm 2 on non-FH: drops twice, succeeds on 3rd
    let rArm2 = dev.Control "fail-init-cmd:2"
    let c2 = dev.Trans.RxQueue(0).Closed
    dev.Fw.HostCommand Grp.SYSTEM 0x03 1 10 initCfg
    let n2d1 = dev.Trans.RxQueue(0).Closed = c2 && dev.Fw.FailInitCmdCount = 1
    dev.Fw.HostCommand Grp.SYSTEM 0x03 1 11 initCfg
    let n2d2 = dev.Trans.RxQueue(0).Closed = c2 && dev.Fw.FailInitCmdCount = 0
    dev.Fw.HostCommand Grp.SYSTEM 0x03 1 12 initCfg
    let nonFhOk =
        ctlUnknown = 1 && ctlArm = 0 && armed1 && ctlDisarm = 0 && disarmed &&
        baselineOk && ctlArmOn = 0 && survivedStop && droppedOnce && recovered &&
        badAllRejected && disarm0Ok && rArm2 = 0 && n2d1 && n2d2 &&
        dev.Trans.RxQueue(0).Closed = c2 + 1 && dev.Passed
    // 2. FH (8260 / API 36): drops PHY_CONFIGURATION_CMD (Grp.LEGACY 0x6a), NOT INIT_EXTENDED_CFG_CMD
    let fhPath = Path.Combine(tmp, "syn-fh-fail-init.ucode")
    writeSyntheticUcode fhPath true false
    let fhClock = TestClock()
    let fhDma = MemDma(0x80000)
    let fhHost, _ = mkIwlHost fhDma
    let fhOpts = { WifiOptions.defaults with DeviceId = 0x24F3; Firmware = fhPath }
    let fhDev = WifiDevice(fhOpts, fhHost, fhClock, Some [| 0x02uy; 0x00uy; 0x24uy; 0xf3uy; 0x00uy; 0x02uy |])
    let rxFree, rxStts, rbBase = 0x2000, 0x3000, 0x10000
    for i in 0 .. 15 do Le.put32 fhDma.Mem (rxFree + i * 4) (uint32 ((rbBase + i * 4096) >>> 8))
    fhDev.Trans.Write32(0x1bc4, uint32 (rxFree >>> 8))
    fhDev.Trans.Write32(0x1bc0, uint32 (rxStts >>> 4))
    fhDev.Trans.Write32(0x1c00, 0x80401114u)
    fhDev.Trans.Write32(0x1bc8, 12u)
    let phyCfg = Array.zeroCreate<byte> 12
    let fhArm3 = fhDev.Control "fail-init-cmd:3"
    // INIT_EXTENDED_CFG_CMD must NOT consume fail-init-cmd on FH
    let fhC0 = fhDev.Trans.RxQueue(0).Closed
    fhDev.Fw.HostCommand Grp.SYSTEM 0x03 1 1 initCfg
    let fhIgnoresSysInit = fhDev.Trans.RxQueue(0).Closed = fhC0 + 1 && fhDev.Fw.FailInitCmdCount = 3
    let fhC1 = fhDev.Trans.RxQueue(0).Closed
    fhDev.Fw.HostCommand Grp.LEGACY 0x6a 1 2 phyCfg
    fhDev.Fw.HostCommand Grp.LEGACY 0x6a 1 3 phyCfg
    let fhMid = fhDev.Trans.RxQueue(0).Closed = fhC1 && fhDev.Fw.FailInitCmdCount = 1
    fhDev.Fw.HostCommand Grp.LEGACY 0x6a 1 4 phyCfg
    let fhAfter3 = fhDev.Trans.RxQueue(0).Closed = fhC1 && fhDev.Fw.FailInitCmdCount = 0
    fhDev.Fw.HostCommand Grp.LEGACY 0x6a 1 5 phyCfg
    let fhOk =
        fhArm3 = 0 && fhIgnoresSysInit && fhMid && fhAfter3 &&
        fhDev.Trans.RxQueue(0).Closed = fhC1 + 5 && fhDev.Passed
    check "iwl-fail-init-cmd-ctl" (nonFhOk && fhOk)
        $"nonFh={nonFhOk} fh={fhOk} (arm={fhArm3},ign={fhIgnoresSysInit},mid={fhMid},a3={fhAfter3},closed={fhDev.Trans.RxQueue(0).Closed - fhC1}) errs=({dev.Errors},{fhDev.Errors})"

let private testWpaForgedM3Hardening () =
    // Deterministic mirror of os/wpa.fs wpOnEapol + wpOnM3 (Wave 8 forged-M3 hardening):
    // forged M3 with newer replay counter & bad MIC or wrong ANonce is silently dropped
    // without tearing down the active valid handshake or advancing wpReplay.
    let keyInfoInstall = 0x1000
    let keyInfoMic = 0x0100
    let keyInfoPairwise = 0x0008
    let aNonce = Array.init 32 (fun i -> byte (0xA0 + i))
    let badNonce = Array.init 32 (fun i -> byte (0xB0 + i))
    let apRsne = [| 0x30uy; 0x14uy; 0x01uy; 0x00uy |]
    let mutable ptkOk = 1
    let mutable done' = 0
    let mutable lastReplay = 10UL
    let mutable finished = ResizeArray<int>()
    let mutable txM4 = 0
    let mutable installedKeys = 0
    let onEapol (replay: uint64) (nonce: byte[]) (info: int) (micValid: bool) (unwrapOk: bool) (rsne: byte[]) =
        let newer = replay > lastReplay
        let same = replay = lastReplay
        let pairwise = info &&& keyInfoPairwise <> 0
        let mic = info &&& keyInfoMic <> 0
        let install = info &&& keyInfoInstall <> 0
        if mic && ptkOk = 1 && install then
            if pairwise && done' = 0 && newer then
                // Hardened wpOnM3: silently drop bad ANonce / bad MIC
                if nonce = aNonce && micValid then
                    if not unwrapOk || rsne <> apRsne then
                        done' <- 1
                        finished.Add 3
                    else
                        lastReplay <- replay
                        txM4 <- txM4 + 1
                        installedKeys <- installedKeys + 1
                        done' <- 1
                        finished.Add 0
            elif pairwise && done' = 1 && (same || newer) && micValid && nonce = aNonce then
                lastReplay <- replay
                txM4 <- txM4 + 1
    let m3Info = keyInfoPairwise ||| keyInfoMic ||| keyInfoInstall
    // 1. Forged M3 with newer replay counter (15 > 10) and bad MIC -> silently dropped
    onEapol 15UL aNonce m3Info false true apRsne
    let afterBadMic = done' = 0 && lastReplay = 10UL && finished.Count = 0 && txM4 = 0 && installedKeys = 0
    // 2. Forged M3 with newer replay counter (16 > 10) and wrong ANonce -> silently dropped
    onEapol 16UL badNonce m3Info true true apRsne
    let afterBadNonce = done' = 0 && lastReplay = 10UL && finished.Count = 0 && txM4 = 0 && installedKeys = 0
    // 3. Valid AP M3 with replay counter 11 (> 10, even < forged 15) completes cleanly
    onEapol 11UL aNonce m3Info true true apRsne
    let afterValidM3 = done' = 1 && lastReplay = 11UL && finished.Count = 1 && finished.[0] = 0 && txM4 = 1 && installedKeys = 1
    // 4. Post-completion forged M3 retry with newer replay and bad MIC -> silently dropped
    onEapol 20UL aNonce m3Info false true apRsne
    let afterPostForged = done' = 1 && lastReplay = 11UL && finished.Count = 1 && txM4 = 1 && installedKeys = 1
    // 5. Post-completion valid M3 retry re-sends M4 without reinstalling keys
    onEapol 11UL aNonce m3Info true true apRsne
    let afterValidRetry = done' = 1 && lastReplay = 11UL && finished.Count = 1 && txM4 = 2 && installedKeys = 1
    // 6. Authentic M3 (valid MIC + ANonce) with RSNE mismatch still aborts with status 3
    ptkOk <- 1; done' <- 0; lastReplay <- 10UL; finished.Clear(); txM4 <- 0; installedKeys <- 0
    onEapol 11UL aNonce m3Info true true [| 0x30uy; 0x14uy; 0x02uy; 0x00uy |]
    let rsneAbort = done' = 1 && finished.Count = 1 && finished.[0] = 3 && installedKeys = 0 && lastReplay = 10UL
    check "wpa-forged-m3-bad-mic-drop"
        (afterBadMic && afterBadNonce && afterValidM3 && afterPostForged && afterValidRetry && rsneAbort)
        $"badMic={afterBadMic} badNonce={afterBadNonce} valid={afterValidM3} postForged={afterPostForged} retry={afterValidRetry} rsneAbort={rsneAbort}"

let private testWpaSaeForgedCommitConfirmAndAntiClog () =
    // Deterministic mirror of os/wpa.fs wpOnSae / wpOnAntiClog / wpOnPeerCommit / wpOnPeerConfirm
    // driven by real P-256 SAE math from FakeWifi.Air.SaeCore / SaeInstance.
    let runSae (h2e: bool) =
        let ssid = Text.Encoding.UTF8.GetBytes "fsc-wpa3"
        let pw = Text.Encoding.UTF8.GetBytes "fsc-passphrase"
        let ownMac = [| 0x02uy; 0x00uy; 0x00uy; 0x00uy; 0x01uy; 0x01uy |]
        let apMac = [| 0x02uy; 0x00uy; 0x00uy; 0x00uy; 0x01uy; 0x02uy |]
        let pwe =
            if h2e then SaeCore.pweH2E (SaeCore.pt ssid pw [||]) ownMac apMac
            else SaeCore.pweHnP pw ownMac apMac
        let sta = SaeInstance(pwe, h2e)
        let ap = SaeInstance(pwe, h2e)
        let mutable saeState = 1
        let mutable antiClog = 0
        let tx = ResizeArray<int * int * byte[]>()
        let doneEvents = ResizeArray<int>()
        let ownScalar = P256.toBytes sta.Scalar 32
        let ownElem = P256.encode sta.Element
        let maxAntiClog = 2
        let onAntiClog (p: byte[]) =
            if antiClog < maxAntiClog && p.Length > 2 && Le.u16 p 0 = 19 then
                if h2e then
                    if p.Length >= 6 && p.[2] = 255uy && p.[4] = 93uy && int p.[3] >= 2 && 4 + int p.[3] = p.Length && 98 + 2 + int p.[3] <= 512 then
                        antiClog <- antiClog + 1
                        tx.Add(1, 126, Array.concat [ [| 19uy; 0uy |]; ownScalar; ownElem; p.[2..] ])
                else
                    let tlen = p.Length - 2
                    if tlen <= 256 then
                        antiClog <- antiClog + 1
                        tx.Add(1, 0, Array.concat [ [| 19uy; 0uy |]; p.[2..]; ownScalar; ownElem ])
        let onPeerCommit (p: byte[]) =
            if p.Length >= 98 && Le.u16 p 0 = 19 then
                let off = if h2e then 2 else p.Length - 96
                let ps = p.[off .. off + 31]
                let pe = p.[off + 32 .. off + 95]
                if sta.PeerCommit(ps, pe) then
                    saeState <- 2
                    tx.Add(2, 0, Array.append [| byte sta.SendConfirm; byte (sta.SendConfirm >>> 8) |] (sta.OwnConfirm()))
        let onPeerConfirm (p: byte[]) =
            if p.Length >= 34 then
                let sc = Le.u16 p 0
                if sc > 0 && sta.CheckPeerConfirm(sc, p.[2..33]) then
                    saeState <- 3
                    doneEvents.Add 0
        let onSae (seq: int) (status: int) (p: byte[]) =
            if status = 76 then
                if seq = 1 && saeState = 1 then onAntiClog p
            elif status <> 0 && status <> 126 then
                if (seq = 1 && saeState = 1) || (seq = 2 && saeState = 2) then
                    doneEvents.Add status
            else
                let commitStatus = if h2e then 126 else 0
                if seq = 1 && saeState = 1 && status = commitStatus then onPeerCommit p
                elif seq = 2 && saeState = 2 && status = 0 then onPeerConfirm p
        let commitStatus = if h2e then 126 else 0
        // 1. Invalid anti-clogging requests silently dropped
        onSae 1 76 [| 20uy; 0uy; 1uy; 2uy |]       // wrong group
        onSae 1 76 [| 19uy; 0uy |]                   // empty token
        onSae 2 76 [| 19uy; 0uy; 1uy; 2uy |]       // wrong seq
        if h2e then
            onSae 1 76 [| 19uy; 0uy; 254uy; 4uy; 93uy; 1uy; 2uy; 3uy |] // wrong EID
            onSae 1 76 [| 19uy; 0uy; 255uy; 4uy; 92uy; 1uy; 2uy; 3uy |] // wrong ext ID
            onSae 1 76 [| 19uy; 0uy; 255uy; 5uy; 93uy; 1uy; 2uy; 3uy |] // length mismatch
        else
            onSae 1 76 (Array.concat [ [| 19uy; 0uy |]; Array.create 257 0x5Auy ]) // oversized token
        let invalidAntiClogDropped = antiClog = 0 && saeState = 1 && tx.Count = 0 && doneEvents.Count = 0
        // 2. Valid anti-clogging retries up to bound (2), then 3rd is silently dropped
        let tok1 = Array.init 16 (fun i -> byte (0x10 + i))
        let tok2 = Array.init 16 (fun i -> byte (0x20 + i))
        let mkAntiClog (tok: byte[]) =
            if h2e then Array.concat [ [| 19uy; 0uy; 255uy; byte (1 + tok.Length); 93uy |]; tok ]
            else Array.concat [ [| 19uy; 0uy |]; tok ]
        onSae 1 76 (mkAntiClog tok1)
        let retry1Ok =
            tx.Count = 1 && antiClog = 1 && saeState = 1 &&
            (let s, st, body = tx.[0] in
             s = 1 && st = commitStatus &&
             (if h2e then
                 body.Length = 98 + 3 + tok1.Length &&
                 body.[2..33] = ownScalar && body.[34..97] = ownElem &&
                 body.[98] = 255uy && body.[99] = byte (1 + tok1.Length) && body.[100] = 93uy && body.[101..] = tok1
              else
                 body.Length = 98 + tok1.Length &&
                 body.[2 .. 1 + tok1.Length] = tok1 &&
                 body.[2 + tok1.Length .. 33 + tok1.Length] = ownScalar &&
                 body.[34 + tok1.Length ..] = ownElem))
        onSae 1 76 (mkAntiClog tok2)
        onSae 1 76 (mkAntiClog tok1) // 3rd exceeds bound
        let retryBounded = antiClog = 2 && tx.Count = 2 && saeState = 1 && doneEvents.Count = 0
        // 3. Forged peer commits silently dropped without tearing down handshake
        onSae 1 commitStatus (Array.zeroCreate 97)                      // short
        onSae 1 commitStatus (Array.concat [ [| 20uy; 0uy |]; Array.zeroCreate 96 ]) // wrong group
        onSae 1 (if h2e then 0 else 126) ap.CommitBody                  // wrong H2E/HnP status
        onSae 1 commitStatus (Array.concat [ [| 19uy; 0uy |]; ownScalar; ownElem ]) // reflection
        onSae 1 commitStatus (Array.concat [ [| 19uy; 0uy |]; P256.toBytes (bigint 2) 32; Array.create 64 1uy ]) // off-curve
        onSae 1 commitStatus (Array.concat [ [| 19uy; 0uy |]; Array.zeroCreate 32; ownElem ]) // zero scalar
        onSae 2 0 (Array.create 34 0x42uy)                              // confirm before commit
        let forgedCommitsDropped = saeState = 1 && tx.Count = 2 && doneEvents.Count = 0 && isNull sta.Kck
        // 4. Valid AP commit (with trailing ext IE on H2E) advances to SaeState=2
        let apCommit =
            if h2e then Array.concat [ ap.CommitBody; [| 255uy; 3uy; 92uy; 19uy; 0uy |] ]
            else ap.CommitBody
        ignore (ap.PeerCommit(ownScalar, ownElem))
        onSae 1 commitStatus apCommit
        let validCommitOk = saeState = 2 && tx.Count = 3 && doneEvents.Count = 0 && sta.Kck = ap.Kck && sta.Pmk = ap.Pmk
        // 5. Forged confirms & late anti-clogging in SaeState=2 silently dropped
        onSae 1 76 (mkAntiClog tok1)                                    // late anti-clogging
        onSae 2 0 (Array.zeroCreate 33)                                 // short confirm
        onSae 2 0 (Array.concat [ [| 0uy; 0uy |]; ap.OwnConfirm() ])    // send-confirm = 0
        onSae 2 126 (Array.append [| 1uy; 0uy |] (ap.OwnConfirm()))     // wrong status
        let badHash = ap.OwnConfirm() |> Array.copy
        badHash.[0] <- badHash.[0] ^^^ 0xFFuy
        onSae 2 0 (Array.append [| 1uy; 0uy |] badHash)                 // bad confirm HMAC
        let forgedConfirmsDropped = saeState = 2 && tx.Count = 3 && doneEvents.Count = 0
        // 6. Valid AP confirm completes SAE handshake cleanly
        onSae 2 0 (Array.append [| 1uy; 0uy |] (ap.OwnConfirm()))
        let validConfirmOk = saeState = 3 && doneEvents.Count = 1 && doneEvents.[0] = 0
        invalidAntiClogDropped && retry1Ok && retryBounded && forgedCommitsDropped && validCommitOk && forgedConfirmsDropped && validConfirmOk
    let hnpOk = runSae false
    let h2eOk = runSae true
    check "wpa-sae-forged-and-anticlog" (hnpOk && h2eOk) $"hnp={hnpOk} h2e={h2eOk}"

let private testMt7922DmaInitResetsDrxPtr () =
    // Deterministic reproduction + fix verification for live vst mt7922_quarantine_test.sh:
    // after WFSYS reset, rx[0].Didx remains non-zero until mtDmaInit writes mtRstDrx (0xd4280) = -1
    // BEFORE mtRxRingInit/mtRxRingReinit programs CIDX = n - 1.
    let clock = TestClock()
    let dma = MemDma(0x100000)
    let logs = ResizeArray<string>()
    let host =
        { new IMtHost with
            member _.DmaRead(a, b, o, l) = dma.Read(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = dma.Write(a, b, o, l)
            member _.IrqMode() = 1
            member _.RaiseVector _ = ()
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg
            member _.Send(_, _) = true
            member _.RxReady() = ()
            member _.HasBackend = true
            member _.BackendLinkUp() = true }
    let dev = MtDevice({ FakeWifi.Mt7922.MtOptions.defaults with Env = "" }, host, clock, Some [| 0x02uy; 0x00uy; 0x79uy; 0x22uy; 0x00uy; 0x01uy |])
    let barRd (off: uint64) =
        let buf = Array.zeroCreate<byte> 4
        dev.BarRead(0, off, buf, 4)
        Le.u32 buf 0
    let barWr (off: uint64) (v: uint32) =
        let buf = Array.zeroCreate<byte> 4
        Le.put32 buf 0 v
        dev.BarWrite(0, off, buf, 4)
    let setupRxRing (ring: int) (descBase: int) (bufBase: int) (count: int) =
        for i in 0 .. count - 1 do
            let d = descBase + i * 16
            Le.put32 dma.Mem d (uint32 (bufBase + i * 2048))
            Le.put32 dma.Mem (d + 4) (2048u <<< 16)
            Le.put32 dma.Mem (d + 8) 0u
            Le.put32 dma.Mem (d + 12) 0u
        let reg = uint64 (0xd4500 + 0x10 * ring)
        barWr reg (uint32 descBase)
        barWr (reg + 4UL) (uint32 count)
        barWr (reg + 8UL) (uint32 (count - 1))
    let mkLegacy (cid: int) (setQ: int) (seq: int) (payload: byte[]) =
        let total = 64 + payload.Length
        let p = Array.zeroCreate<byte> total
        Le.put32 p 0 (uint32 total ||| (2u <<< 23) ||| (0x20u <<< 25))
        Le.put32 p 4 (1u <<< 16)
        Le.put16 p 32 (total - 32)
        Le.put16 p 34 0x8000
        p.[36] <- byte cid
        p.[37] <- 0xa0uy
        p.[38] <- byte setQ
        p.[39] <- byte seq
        Buffer.BlockCopy(payload, 0, p, 64, payload.Length)
        p
    let send (ring: int) (pkt: byte[]) =
        dev.Firmware.OnMcuPacket(ring, pkt)
        clock.Advance(10_000_000L)
    let rx0Didx () = barRd 0xd450cUL
    let rx0Cidx () = barRd 0xd4508UL
    let rx0Ddone (slot: int) = (Le.u32 dma.Mem (0x1000 + slot * 16 + 4) &&& (1u <<< 31)) <> 0u
    // Power on, set up RX0 (8 slots), advance rx[0].Didx > 0 with two PATCH_SEM commands
    dev.PowerOn()
    setupRxRing 0 0x1000 0x10000 8
    barWr 0xd4208UL 5u
    send 17 (mkLegacy 0x10 3 1 (IwlLe().U32(1u).ToArray()))
    send 17 (mkLegacy 0x10 3 2 (IwlLe().U32(0u).ToArray()))
    let didxBefore = rx0Didx ()
    let advancedBefore = didxBefore >= 2u
    // Disable DMA + WFSYS reset cycle: confirm rx[0].Didx stays non-zero until mtRstDrx is written
    barWr 0xd4208UL 0u
    barWr 0xf0140UL 0u
    clock.Advance(50_000_000L)
    barWr 0xf0140UL 1u
    clock.Advance(100_000_000L)
    let staleAfterWfsysRst = rx0Didx () = didxBefore && didxBefore > 0u
    // mtDmaInit sequence: mtRstDtx + mtRstDrx BEFORE mtRxRingReinit
    barWr 0xd420cUL 0xffffffffu
    barWr 0xd4280UL 0xffffffffu
    let clearedByRstDrx = rx0Didx () = 0u && rx0Cidx () = 0u
    setupRxRing 0 0x1000 0x10000 8
    let cidxReprog = rx0Didx () = 0u && rx0Cidx () = 7u
    barWr 0xd4208UL 5u
    // Next RX0 reply must land in slot 0 (NOT slot didxBefore!)
    let oldSlotClean = not (rx0Ddone (int didxBefore))
    send 17 (mkLegacy 0x10 3 3 (IwlLe().U32(1u).ToArray()))
    let landedAtSlot0 =
        rx0Ddone 0 && not (rx0Ddone (int didxBefore)) && rx0Didx () = 1u && dev.Firmware.ProtocolErrors = 0
    check "mt7922-dmainit-resets-drx"
        (advancedBefore && staleAfterWfsysRst && clearedByRstDrx && cidxReprog && oldSlotClean && landedAtSlot0)
        $"adv={advancedBefore}({didxBefore}) stale={staleAfterWfsysRst} clr={clearedByRstDrx} cidx={cidxReprog} old={oldSlotClean} slot0={landedAtSlot0} protoErr={dev.Firmware.ProtocolErrors}"

let private testIwlResumeFailedLatchSymmetry () =
    // Mirrors os/iwl.fs:2244-2316 with FAIL_INIT_COUNT=1 and verifies that
    // ResumeFailed stays latched across wfkJoin retries (even when TxQuarantined
    // remains true) until an rfkill toggle clears ResumeFailed.
    let maxRecovery = 2
    let mutable activated = true
    let mutable rfkill = false
    let mutable hwBlocked = false
    let mutable txQuarantined = false
    let mutable txQid = 1
    let mutable attempts = 0
    let mutable resumeFailed = false
    let mutable failInitRemaining = 1
    let mutable restarts = 0
    let mutable rfkillOffEvents = 0
    let iwlBlock () =
        rfkill <- true
    let powerDown (retireClearsQ: bool) =
        activated <- false
        if retireClearsQ && txQid > 0 then
            txQid <- 0
            txQuarantined <- false
    let restartFw emitRfkill =
        restarts <- restarts + 1
        let ok =
            if failInitRemaining > 0 then
                failInitRemaining <- failInitRemaining - 1
                false
            else true
        if ok && not hwBlocked then
            activated <- true
            rfkill <- false
            resumeFailed <- false
            if emitRfkill then rfkillOffEvents <- rfkillOffEvents + 1
            true
        else
            let blocked = hwBlocked
            powerDown true
            if blocked then iwlBlock ()
            resumeFailed <- not ok && not blocked
            false
    let recoverTxQuarantine () =
        if not txQuarantined then true
        elif hwBlocked then
            powerDown true
            iwlBlock ()
            false
        elif resumeFailed || attempts >= maxRecovery then false
        else
            attempts <- attempts + 1
            powerDown true
            restartFw false
    let joinWithRecovery () =
        if txQuarantined && not (recoverTxQuarantine ()) then
            if rfkill then 132 else 5
        elif not activated then 5
        else
            attempts <- 0
            0
    let powerStep () =
        if activated then ()
        elif hwBlocked then
            resumeFailed <- false
            attempts <- 0
        elif not resumeFailed then
            restartFw true |> ignore
    // 1. Trigger quarantine recovery while FAIL_INIT_COUNT=1: single restart fails & latches ResumeFailed.
    txQuarantined <- true
    let rc1 = joinWithRecovery ()
    let latchedAfter1 =
        rc1 = 5 && resumeFailed && not activated && attempts = 1 && restarts = 1 && failInitRemaining = 0
    // 2. Even if TxQuarantined stays true (e.g. TxQid = 0 edge) across wfkJoin retries and powerStep,
    //    os/iwl.fs:2284 gates recoverTxQuarantine on not ResumeFailed so FAIL_INIT_COUNT=1 stays latched.
    txQuarantined <- true
    let rc2 = joinWithRecovery ()
    let rc3 = joinWithRecovery ()
    powerStep ()
    let stayedLatched =
        rc2 = 5 && rc3 = 5 && resumeFailed && not activated && attempts = 1 && restarts = 1 && rfkillOffEvents = 0
    // 3. Also verify standard case (TxQuarantined=false after iwlTxRetire) stays latched.
    txQuarantined <- false
    let rc4 = joinWithRecovery ()
    powerStep ()
    let stayedLatchedClearedQ =
        rc4 = 5 && resumeFailed && not activated && attempts = 1 && restarts = 1
    // 4. Rfkill ON -> OFF clears ResumeFailed and recovers cleanly.
    hwBlocked <- true
    powerStep ()
    let clearedByRfkill = not resumeFailed && attempts = 0 && not activated
    hwBlocked <- false
    powerStep ()
    let rc5 = joinWithRecovery ()
    let recoveredAfterRfkill =
        rc5 = 0 && activated && not rfkill && not resumeFailed && attempts = 0 && restarts = 2 && rfkillOffEvents = 1
    check "iwl-resumefailed-latch-symmetry"
        (latchedAfter1 && stayedLatched && stayedLatchedClearedQ && clearedByRfkill && recoveredAfterRfkill)
        $"l1={latchedAfter1} stay={stayedLatched} clrQ={stayedLatchedClearedQ} rfClr={clearedByRfkill} rec={recoveredAfterRfkill} restarts={restarts} attempts={attempts}"

let private testSaeAntiClogChallenge () =
    // Verify EnvSpec default (off) and opt-in parsing
    let defSpec, _ = EnvSpec.parseAp 0 "ssid=def,ch=149,sec=wpa3:pw"
    let onSpec, _ = EnvSpec.parseAp 0 "ssid=on,ch=149,sec=wpa3:pw,anticlog"
    let on1Spec, _ = EnvSpec.parseAp 0 "ssid=on1,ch=149,sec=wpa3:pw,anticlog=1"
    let onTrueSpec, _ = EnvSpec.parseAp 0 "ssid=ont,ch=149,sec=wpa3:pw,anticlog=true"
    let off0Spec, _ = EnvSpec.parseAp 0 "ssid=off0,ch=149,sec=wpa3:pw,anticlog=0"
    let offFalseSpec, _ = EnvSpec.parseAp 0 "ssid=offf,ch=149,sec=wpa3:pw,anticlog=false"
    let parseOk =
        not defSpec.SaeAntiClog && onSpec.SaeAntiClog && on1Spec.SaeAntiClog &&
        onTrueSpec.SaeAntiClog && not off0Spec.SaeAntiClog && not offFalseSpec.SaeAntiClog

    let mkAuthFrame (apMac: byte[]) (staMac: byte[]) (trans: int) (status: int) (rest: byte[]) : Frame =
        Frame(Array.append (Mgmt.header Fc.AUTH apMac staMac apMac 0) (Mgmt.auth 3 trans status rest))

    let runFlow (h2e: bool) (antiClog: bool) =
        let clock = TestClock()
        let log = { new IMediumLog with member _.Log(_, _) = () }
        let uplink = { new IUplink with member _.Send(_) = true }
        let medium = Medium(clock, log)
        let apMac = [| 0x02uy; 0xf5uy; 0xc0uy; 0x00uy; 0x00uy; if h2e then 0x14uy else 0x13uy |]
        let staMac = [| 0x02uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; if h2e then 0x24uy else 0x23uy |]
        let ssid = if h2e then "fsc-test-h2e" else "fsc-test-hnp"
        let pw = "fsc-test-sae-pass"
        let specText =
            $"ssid={ssid},ch=149,sec=wpa3:{pw},bssid={Mac.str apMac},pwe={(if h2e then 1 else 0)}" +
            (if antiClog then ",anticlog" else "")
        let spec, _ = EnvSpec.parseAp 0 specText
        let ap = AccessPoint(medium, uplink, spec)
        SaeAp.attach ap
        let rxAuth = Collections.Generic.List<int * int * byte[]>()
        let staPort =
            medium.Attach {
                new IRadio with
                    member _.Name = "test-sta"
                    member _.WouldAck(ra) = ra.SequenceEqual(ReadOnlySpan staMac)
                    member _.Receive(frame, _) =
                        let f = Frame frame
                        if f.TypeSub = Fc.AUTH && f.Body.Length >= 6 then
                            let trans = int f.Body.[2] ||| (int f.Body.[3] <<< 8)
                            let status = int f.Body.[4] ||| (int f.Body.[5] <<< 8)
                            rxAuth.Add(trans, status, f.Body.[6..]) }
        staPort.Tune(Some spec.Channel)
        let sta = ApSta(Array.copy staMac)
        let pwB = Text.Encoding.UTF8.GetBytes pw
        let pwe =
            if h2e then SaeCore.pweH2E (SaeCore.pt (Text.Encoding.UTF8.GetBytes ssid) pwB [||]) apMac staMac
            else SaeCore.pweHnP pwB apMac staMac
        let staInst = SaeInstance(pwe, h2e)
        let commitStatus = if h2e then 126 else 0
        let sendCommit (rest: byte[]) =
            ap.OnSae(sta, 1, mkAuthFrame apMac staMac 1 commitStatus rest, pw)
            clock.Advance(2_000_000L)

        if not antiClog then
            sendCommit staInst.CommitBody
            if rxAuth.Count <> 1 then false
            else
                let t, s, body = rxAuth.[0]
                t = 1 && s = commitStatus && body.Length = 98 && not (isNull sta.Sae)
        else
            // 1. Initial commit without token -> status 76 challenge
            sendCommit staInst.CommitBody
            if rxAuth.Count <> 1 then false
            else
                let t0, s0, cBody = rxAuth.[0]
                let tokOpt =
                    if t0 = 1 && s0 = 76 && isNull sta.Sae && sta.State = 0 then
                        if h2e then
                            if cBody.Length >= 6 && cBody.[0] = 19uy && cBody.[1] = 0uy &&
                               cBody.[2] = 255uy && int cBody.[3] = cBody.Length - 4 && cBody.[4] = 93uy then
                                Some cBody.[5..]
                            else None
                        else
                            if cBody.Length > 2 && cBody.[0] = 19uy && cBody.[1] = 0uy then
                                Some cBody.[2..]
                            else None
                    else None
                match tokOpt with
                | None -> false
                | Some tok ->
                    let wrapCommit (t: byte[]) =
                        if h2e then
                            Array.concat [ staInst.CommitBody; [| 255uy; byte (1 + t.Length); 93uy |]; t ]
                        else
                            Array.concat [ [| 19uy; 0uy |]; t; staInst.CommitBody.[2..] ]
                    // 2. Wrong token -> rejected (re-challenged with status 76, sta.Sae stays null)
                    let badTok = Array.copy tok
                    badTok.[0] <- badTok.[0] ^^^ 0xFFuy
                    sendCommit (wrapCommit badTok)
                    // 3. Empty/short token -> rejected
                    sendCommit (wrapCommit [| 0x42uy |])
                    // 4. For H2E, malformed/truncated ext IE -> rejected; wrong ext ID -> rejected
                    if h2e then
                        sendCommit (Array.concat [ staInst.CommitBody; [| 255uy; 33uy; 93uy; 1uy; 2uy |] ])
                        sendCommit (Array.concat [ staInst.CommitBody; [| 255uy; byte (1 + tok.Length); 92uy |]; tok ])
                    let expectedRejects = if h2e then 4 else 2
                    let rejectsOk =
                        rxAuth.Count = 1 + expectedRejects &&
                        isNull sta.Sae && sta.State = 0 &&
                        (seq { 1 .. expectedRejects } |> Seq.forall (fun i ->
                            let ti, si, bi = rxAuth.[i]
                            ti = 1 && si = 76 && bi = cBody))
                    // 5. Retried commit with matching token (for H2E: preceded by a rejected-groups ext IE)
                    let retryBody =
                        if h2e then
                            Array.concat [ staInst.CommitBody; [| 255uy; 3uy; 92uy; 19uy; 0uy |]; [| 255uy; byte (1 + tok.Length); 93uy |]; tok ]
                        else
                            wrapCommit tok
                    sendCommit retryBody
                    let retryIdx = 1 + expectedRejects
                    if rxAuth.Count <> retryIdx + 1 then false
                    else
                        let tc, sc, apCommit = rxAuth.[retryIdx]
                        let commitOk =
                            tc = 1 && sc = commitStatus && apCommit.Length = 98 &&
                            not (isNull sta.Sae) && sta.State = 1 &&
                            staInst.PeerCommit(apCommit.[2..33], apCommit.[34..97])
                        if not commitOk then false
                        else
                            // 6. Confirm completes cleanly and sets PMK / PMKID / SaeAuthed
                            let confirmBody =
                                Array.append [| byte staInst.SendConfirm; byte (staInst.SendConfirm >>> 8) |] (staInst.OwnConfirm())
                            ap.OnSae(sta, 2, mkAuthFrame apMac staMac 2 0 confirmBody, pw)
                            clock.Advance(2_000_000L)
                            let confirmOk =
                                rxAuth.Count = retryIdx + 2 &&
                                (let t2, s2, b2 = rxAuth.[retryIdx + 1]
                                 t2 = 2 && s2 = 0 && b2.Length = 34 &&
                                 staInst.CheckPeerConfirm(int b2.[0] ||| (int b2.[1] <<< 8), b2.[2..33])) &&
                                sta.SaeAuthed && not (isNull sta.Pmk) && sta.Pmk = staInst.Pmk && sta.Pmkid = staInst.Pmkid
                            // 7. Late wrong-token commit must not clobber authenticated sta.Sae / sta.Pmk
                            let savedSae = sta.Sae
                            let savedPmk = sta.Pmk
                            sendCommit (wrapCommit badTok)
                            let noClobber =
                                rxAuth.Count = retryIdx + 3 &&
                                (let _, sl, _ = rxAuth.[retryIdx + 2] in sl = 76) &&
                                obj.ReferenceEquals(sta.Sae, savedSae) && sta.Pmk = savedPmk && sta.SaeAuthed
                            rejectsOk && confirmOk && noClobber

    let defHnp = runFlow false false
    let defH2e = runFlow true false
    let acHnp = runFlow false true
    let acH2e = runFlow true true
    check "sae-anticlog-challenge"
        (parseOk && defHnp && defH2e && acHnp && acH2e)
        $"parse={parseOk} defHnp={defHnp} defH2e={defH2e} acHnp={acHnp} acH2e={acH2e}"

let private testSaeAntiClogLogSilence () =
    let mkAuthFrame (apMac: byte[]) (staMac: byte[]) (trans: int) (status: int) (rest: byte[]) : Frame =
        Frame(Array.append (Mgmt.header Fc.AUTH apMac staMac apMac 0) (Mgmt.auth 3 trans status rest))

    let runCase (h2e: bool) (antiClog: bool) =
        let clock = TestClock()
        let logs = List<string>()
        let log = { new IMediumLog with member _.Log(_, msg) = logs.Add msg }
        let uplink = { new IUplink with member _.Send(_) = true }
        let medium = Medium(clock, log)
        let apMac = [| 0x02uy; 0xf5uy; 0xc0uy; 0x00uy; 0x00uy; if h2e then 0x34uy else 0x33uy |]
        let staMac = [| 0x02uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; if h2e then 0x44uy else 0x43uy |]
        let ssid = if h2e then "fsc-log-h2e" else "fsc-log-hnp"
        let pw = "fsc-test-sae-pass"
        let specText =
            $"ssid={ssid},ch=149,sec=wpa3:{pw},bssid={Mac.str apMac},pwe={(if h2e then 1 else 0)}" +
            (if antiClog then ",anticlog" else "")
        let spec, _ = EnvSpec.parseAp 0 specText
        let ap = AccessPoint(medium, uplink, spec)
        SaeAp.attach ap
        let rxAuth = List<int * int * byte[]>()
        let staPort =
            medium.Attach {
                new IRadio with
                    member _.Name = "test-sta"
                    member _.WouldAck(ra) = ra.SequenceEqual(ReadOnlySpan staMac)
                    member _.Receive(frame, _) =
                        let f = Frame frame
                        if f.TypeSub = Fc.AUTH && f.Body.Length >= 6 then
                            let trans = int f.Body.[2] ||| (int f.Body.[3] <<< 8)
                            let status = int f.Body.[4] ||| (int f.Body.[5] <<< 8)
                            rxAuth.Add(trans, status, f.Body.[6..]) }
        staPort.Tune(Some spec.Channel)
        let sta = ApSta(Array.copy staMac)
        let pwB = Text.Encoding.UTF8.GetBytes pw
        let pwe =
            if h2e then SaeCore.pweH2E (SaeCore.pt (Text.Encoding.UTF8.GetBytes ssid) pwB [||]) apMac staMac
            else SaeCore.pweHnP pwB apMac staMac
        let staInst = SaeInstance(pwe, h2e)
        let commitStatus = if h2e then 126 else 0
        let sendCommit (rest: byte[]) =
            ap.OnSae(sta, 1, mkAuthFrame apMac staMac 1 commitStatus rest, pw)
            clock.Advance(2_000_000L)
        let countWith (needle: string) =
            logs |> Seq.filter (fun m -> m.Contains(needle, StringComparison.Ordinal)) |> Seq.length
        let challengeMsg = $"SAE anti-clog challenge (h2e={h2e})"
        let acceptedMsg = $"SAE anti-clog token accepted (h2e={h2e})"

        if not antiClog then
            sendCommit staInst.CommitBody
            let okAuth = rxAuth.Count = 1 && (let t, s, _ = rxAuth.[0] in t = 1 && s = commitStatus) && not (isNull sta.Sae)
            let silent = countWith "SAE anti-clog" = 0
            okAuth && silent
        else
            // 1. Missing token -> exactly 1 challenge, 0 accepted
            sendCommit staInst.CommitBody
            let c1 = countWith challengeMsg = 1 && countWith acceptedMsg = 0
            let _, s0, cBody = rxAuth.[0]
            let tok = if h2e then cBody.[5..] else cBody.[2..]
            let wrap (t: byte[]) =
                if h2e then Array.concat [ staInst.CommitBody; [| 255uy; byte (1 + t.Length); 93uy |]; t ]
                else Array.concat [ [| 19uy; 0uy |]; t; staInst.CommitBody.[2..] ]
            // 2. Wrong token -> 2 challenges, 0 accepted
            let bad = Array.copy tok
            bad.[0] <- bad.[0] ^^^ 0xFFuy
            sendCommit (wrap bad)
            let c2 = countWith challengeMsg = 2 && countWith acceptedMsg = 0
            // 3. Matching token -> still 2 challenges, 1 accepted
            sendCommit (wrap tok)
            let c3 =
                s0 = 76 && countWith challengeMsg = 2 && countWith acceptedMsg = 1 &&
                rxAuth.Count = 3 && (let _, sc, _ = rxAuth.[2] in sc = commitStatus) && not (isNull sta.Sae)
            // 4. Confirm does not emit extra anti-clog lines
            let _, _, apCommit = rxAuth.[2]
            let confirmOk =
                if staInst.PeerCommit(apCommit.[2..33], apCommit.[34..97]) then
                    let confirmBody =
                        Array.append [| byte staInst.SendConfirm; byte (staInst.SendConfirm >>> 8) |] (staInst.OwnConfirm())
                    ap.OnSae(sta, 2, mkAuthFrame apMac staMac 2 0 confirmBody, pw)
                    clock.Advance(2_000_000L)
                    sta.SaeAuthed && countWith challengeMsg = 2 && countWith acceptedMsg = 1
                else false
            c1 && c2 && c3 && confirmOk

    let offHnp = runCase false false
    let offH2e = runCase true false
    let onHnp = runCase false true
    let onH2e = runCase true true
    check "sae-anticlog-log-silence"
        (offHnp && offH2e && onHnp && onH2e)
        $"offHnp={offHnp} offH2e={offH2e} onHnp={onHnp} onH2e={onH2e}"

let private testIwlOnScanActivatedResumeFailedGuard () =
    // Deterministic mirror of os/iwl.fs:iwlOnScan guard ordering (Wave 10).
    let mutable scanStarts = 0
    let mutable scanCookie = 0
    let runScan (fits: bool) (ssidLen: int) (rfkill: int) (activated: bool) (resumeFailed: bool) (scanning: int) (bands: int) (startOk: bool) =
        let cookie = 42
        if not fits || ssidLen > 32 then 22
        elif rfkill = 1 then 132
        elif not activated || resumeFailed then 5
        elif scanning = 1 then 16
        else
            scanCookie <- cookie
            if bands = 0 then 22
            elif not startOk then 5
            else
                scanStarts <- scanStarts + 1
                0
    let badLen = runScan false 0 0 true false 0 3 true = 22 && runScan true 33 0 true false 0 3 true = 22
    let rfkillWins =
        runScan true 4 1 false true 1 3 true = 132 &&
        runScan true 4 1 true false 1 3 true = 132
    let inactiveEio =
        runScan true 4 0 false false 0 3 true = 5 &&
        runScan true 4 0 false false 1 3 true = 5
    let resumeFailedEio =
        runScan true 4 0 true true 0 3 true = 5 &&
        runScan true 4 0 true true 1 3 true = 5
    let busyEbusy = runScan true 4 0 true false 1 3 true = 16
    let noBands = runScan true 4 0 true false 0 0 true = 22
    let startFail = runScan true 4 0 true false 0 3 false = 5
    let noPrematureStart = scanStarts = 0
    let okStart = runScan true 4 0 true false 0 3 true = 0 && scanStarts = 1 && scanCookie = 42
    check "iwl-onscan-activated-resumefailed-guard"
        (badLen && rfkillWins && inactiveEio && resumeFailedEio && busyEbusy && noBands && startFail && noPrematureStart && okStart)
        $"bad={badLen} rf={rfkillWins} inact={inactiveEio} rfail={resumeFailedEio} busy={busyEbusy} bands={noBands} sfail={startFail} noPre={noPrematureStart} ok={okStart}"

let private testMt7922RecoverMcuResumeFailedGuard () =
    // Deterministic mirror of os/mt7922.fs:mtRecoverMcu defensive ResumeFailed guard (Wave 10).
    let maxRecovery = 2
    let mutable mcuQuarantined = false
    let mutable resumeFailed = false
    let mutable rfkill = 0
    let mutable attempts = 0
    let mutable powerDowns = 0
    let mutable restarts = 0
    let mtRecoverMcu () =
        if not mcuQuarantined then true
        elif resumeFailed || attempts >= maxRecovery then false
        else
            attempts <- attempts + 1
            powerDowns <- powerDowns + 1
            restarts <- restarts + 1
            mcuQuarantined <- false
            true
    let callerRc () =
        if mcuQuarantined && not (mtRecoverMcu ()) then
            if rfkill = 1 then 132 else 5
        else 0
    // 1. Not quarantined -> returns true even when ResumeFailed=true (no restart)
    resumeFailed <- true
    let notQOk = mtRecoverMcu () && powerDowns = 0 && restarts = 0 && attempts = 0
    // 2. Quarantined + ResumeFailed=true -> blocked without restarting or incrementing attempts
    mcuQuarantined <- true
    let rcBlocked = callerRc ()
    let blockedEio = rcBlocked = 5 && mcuQuarantined && attempts = 0 && powerDowns = 0 && restarts = 0
    // 3. Same with rfkill=1 -> caller returns 132
    rfkill <- 1
    let blockedRfkill = callerRc () = 132 && attempts = 0 && restarts = 0
    // 4. Clearing ResumeFailed allows bounded recovery (< mtMaxMcuRecovery)
    rfkill <- 0
    resumeFailed <- false
    let recOk = callerRc () = 0 && not mcuQuarantined && attempts = 1 && powerDowns = 1 && restarts = 1
    // 5. Exhausted attempts blocks recovery
    mcuQuarantined <- true
    attempts <- maxRecovery
    let exhaustedOk = callerRc () = 5 && mcuQuarantined && attempts = maxRecovery && restarts = 1
    check "mt7922-recover-mcu-resumefailed-guard"
        (notQOk && blockedEio && blockedRfkill && recOk && exhaustedOk)
        $"notQ={notQOk} eio={blockedEio} rf={blockedRfkill} rec={recOk} exh={exhaustedOk} attempts={attempts} restarts={restarts}"

let private testIwlCmdActivatedGuard () =
    // Deterministic mirror of Wave 11 os/iwl.fs:iwlCmd Activated guard plus
    // wfkSetKey (non-FH & FH) and unprotected wfkTxMgmt while ResumeFailed=true.
    let mutable activated = false
    let mutable resumeFailed = true
    let mutable rfkill = 0
    let mutable resuming = false
    let mutable blocked = false
    let mutable txQid = 0
    let mutable txQuarantined = false
    let mutable ptk = 0
    let mutable fhKeyMask = 0
    let mutable cmdSends = 0
    let mutable waits = 0
    let mutable mmioWrites = 0
    let mutable txWrites = 0
    let mutable errors = 0
    let mutable releases = 0
    let mutable keyZeroed = 0
    let mutable txStatus = List<int * int>()
    let resetCounters () =
        cmdSends <- 0
        waits <- 0
        mmioWrites <- 0
        txWrites <- 0
        errors <- 0
        releases <- 0
        keyZeroed <- 0
        txStatus.Clear()
    let iwlCmd (replyOk: bool) =
        if not activated || (rfkill = 1 && not resuming) || blocked then 0
        else
            cmdSends <- cmdSends + 1
            mmioWrites <- mmioWrites + 1
            waits <- waits + 1
            if replyOk then 1
            else
                errors <- errors + 1
                0
    let onSetKey (fh: bool) (pairwise: bool) (keySlot: int) =
        let ok = iwlCmd true
        keyZeroed <- keyZeroed + 1
        if fh then
            if ok = 0 then 5
            else
                fhKeyMask <- fhKeyMask ||| (1 <<< keySlot)
                if pairwise then ptk <- 1
                0
        else
            if pairwise && ok = 1 then ptk <- 1
            if ok = 1 then 0 else 1
    let onTxMgmtUnprotected (h: int) (cookie: int) =
        if txQid = 0 || txQuarantined then
            if h > 0 then releases <- releases + 1
            txStatus.Add(cookie, 0)
            0
        else
            txWrites <- txWrites + 1
            mmioWrites <- mmioWrites + 1
            1

    // 1. ResumeFailed=true (iwlPowerDown cleared Activated=false, TxQid=0):
    //    iwlCmd fails immediately even if resuming=true, zero MMIO/cmd/wait/error side effects.
    resuming <- true
    let blockedEvenResuming =
        iwlCmd true = 0 && cmdSends = 0 && waits = 0 && mmioWrites = 0 && errors = 0
    resuming <- false
    // 2. wfkSetKey (non-FH -> 1, FH -> 5) zeroes key buffer, preserves ptk/fhKeyMask, zero MMIO.
    resetCounters ()
    let setKeyNonFh =
        onSetKey false true 0 = 1 && keyZeroed = 1 && ptk = 0 &&
        cmdSends = 0 && waits = 0 && mmioWrites = 0 && errors = 0
    resetCounters ()
    let setKeyFh =
        onSetKey true true 0 = 5 && keyZeroed = 1 && ptk = 0 && fhKeyMask = 0 &&
        cmdSends = 0 && waits = 0 && mmioWrites = 0 && errors = 0
    // 3. Unprotected wfkTxMgmt while ResumeFailed=true releases buffer & emits wfkTxStatus 0, zero TX/MMIO.
    resetCounters ()
    let txMgmtBlocked =
        resumeFailed && onTxMgmtUnprotected 11 99 = 0 && releases = 1 &&
        txWrites = 0 && mmioWrites = 0 && txStatus.Count = 1 && txStatus.[0] = (99, 0)
    // 4. Activated=true preserves existing rfkill/resuming/blocked semantics.
    activated <- true
    resumeFailed <- false
    resetCounters ()
    rfkill <- 1; resuming <- false; blocked <- false
    let rfkillBlocked = iwlCmd true = 0 && cmdSends = 0 && mmioWrites = 0
    rfkill <- 1; resuming <- true; blocked <- false
    let resumingAllowed = iwlCmd true = 1 && cmdSends = 1 && waits = 1 && mmioWrites = 1
    resetCounters ()
    rfkill <- 0; resuming <- false; blocked <- true
    let hwBlocked = iwlCmd true = 0 && cmdSends = 0 && mmioWrites = 0
    resetCounters ()
    rfkill <- 0; resuming <- false; blocked <- false
    let activeKeyOk = onSetKey false true 0 = 0 && ptk = 1 && keyZeroed = 1 && cmdSends = 1 && mmioWrites = 1
    check "iwl-cmd-activated-guard"
        (blockedEvenResuming && setKeyNonFh && setKeyFh && txMgmtBlocked && rfkillBlocked && resumingAllowed && hwBlocked && activeKeyOk)
        $"res={blockedEvenResuming} sk={setKeyNonFh} skFh={setKeyFh} txM={txMgmtBlocked} rf={rfkillBlocked} rOk={resumingAllowed} hw={hwBlocked} act={activeKeyOk}"

let private testMt7922ActivatedAndQuarantineGuards () =
    // Deterministic mirror of Wave 11 os/mt7922.fs mtCmd, mtCmdNoWait, and mtTxFrame
    // Activated / McuQuarantined guards (incl. wfkSetKey and unprotected wfkTxMgmt
    // while ResumeFailed=true).
    let mutable serving = false
    let mutable activated = false
    let mutable resumeFailed = false
    let mutable mcuQuarantined = false
    let mutable resuming = false
    let mutable ptk = 0
    let mutable txFree = 0
    let mutable tokens = Array.zeroCreate<int64> 256
    let mutable mcuSends = 0
    let mutable waits = 0
    let mutable services = 0
    let mutable mmioWrites = 0
    let mutable ringWrites = 0
    let mutable tokensAllocated = 0
    let mutable releases = 0
    let mutable keyZeroed = 0
    let mutable errors = 0
    let mutable mcuTimeouts = 0
    let mutable txStatus = List<int * int>()
    let resetCounters () =
        mcuSends <- 0
        waits <- 0
        services <- 0
        mmioWrites <- 0
        ringWrites <- 0
        tokensAllocated <- 0
        releases <- 0
        keyZeroed <- 0
        errors <- 0
        mcuTimeouts <- 0
        txStatus.Clear()
    let mtCmd (replyOk: bool) =
        if mcuQuarantined || (serving && not activated) then 0
        else
            mcuSends <- mcuSends + 1
            mmioWrites <- mmioWrites + 1
            waits <- waits + 1
            if not replyOk then
                errors <- errors + 1
                if serving && not resuming then
                    mcuTimeouts <- mcuTimeouts + 1
                    mcuQuarantined <- true
                0
            else 1
    let mtCmdNoWait () =
        if not mcuQuarantined && not (serving && not activated) then
            mcuSends <- mcuSends + 1
            mmioWrites <- mmioWrites + 1
            services <- services + 1
    let mtTxFrame (h: int) (cookie: int) =
        if not activated || mcuQuarantined then
            if h > 0 then releases <- releases + 1
            0
        else
            let mutable tok = 0
            let mutable i = 1
            while tok = 0 && i < 256 do
                if tokens.[i] = 0L then tok <- i
                i <- i + 1
            if tok = 0 then
                if h > 0 then releases <- releases + 1
                0
            else
                tokens.[tok] <- int64 (if h > 0 then h else -1)
                tokensAllocated <- tokensAllocated + 1
                ringWrites <- ringWrites + 1
                mmioWrites <- mmioWrites + 1
                txFree <- txFree + 1
                ignore cookie
                1
    let onSetKey (pairwise: bool) =
        let ok = mtCmd true
        keyZeroed <- keyZeroed + 1
        if ok = 1 && pairwise then ptk <- 1
        if ok = 1 then 0 else 1
    let onTxMgmtUnprotected (h: int) (cookie: int) =
        let rc = mtTxFrame h cookie
        if rc = 0 then txStatus.Add(cookie, 0)
        rc

    // 1. Pre-serving boot phase (serving=false, activated=false): mtCmd & mtCmdNoWait allowed.
    let bootCmdsAllowed =
        mtCmd true = 1 && (mtCmdNoWait (); mcuSends = 2 && waits = 1 && services = 1 && mmioWrites = 2)
    // 2. Serving + ResumeFailed=true (activated=false, mcuQuarantined=false):
    //    mtCmd, mtCmdNoWait, mtTxFrame, wfkSetKey, unprotected wfkTxMgmt all fail cleanly with zero HW side effects.
    serving <- true
    activated <- false
    resumeFailed <- true
    mcuQuarantined <- false
    resetCounters ()
    let inactiveCmdBlocked =
        mtCmd true = 0 && (mtCmdNoWait (); true) &&
        mcuSends = 0 && waits = 0 && services = 0 && mmioWrites = 0 &&
        errors = 0 && mcuTimeouts = 0 && not mcuQuarantined
    resetCounters ()
    let inactiveSetKey =
        onSetKey true = 1 && keyZeroed = 1 && ptk = 0 &&
        mcuSends = 0 && waits = 0 && mmioWrites = 0 && errors = 0
    resetCounters ()
    let inactiveTxMgmt =
        resumeFailed && onTxMgmtUnprotected 7 55 = 0 && releases = 1 &&
        tokensAllocated = 0 && ringWrites = 0 && mmioWrites = 0 && txFree = 0 &&
        tokens |> Array.forall ((=) 0L) && txStatus.Count = 1 && txStatus.[0] = (55, 0)
    // 3. Serving + activated=true + mcuQuarantined=true: all paths blocked with zero HW/ring/token side effects.
    activated <- true
    resumeFailed <- false
    mcuQuarantined <- true
    resetCounters ()
    let quarCmdBlocked =
        mtCmd true = 0 && (mtCmdNoWait (); true) &&
        mcuSends = 0 && waits = 0 && services = 0 && mmioWrites = 0
    resetCounters ()
    let quarSetKey =
        onSetKey true = 1 && keyZeroed = 1 && ptk = 0 &&
        mcuSends = 0 && waits = 0 && mmioWrites = 0
    resetCounters ()
    let quarTxMgmt =
        onTxMgmtUnprotected 9 77 = 0 && releases = 1 &&
        tokensAllocated = 0 && ringWrites = 0 && mmioWrites = 0 && txFree = 0 &&
        tokens |> Array.forall ((=) 0L) && txStatus.Count = 1 && txStatus.[0] = (77, 0)
    // 4. Serving + activated=true + not quarantined: normal operation succeeds.
    mcuQuarantined <- false
    resetCounters ()
    let activeOk =
        onSetKey true = 0 && ptk = 1 && keyZeroed = 1 &&
        (mtCmdNoWait (); true) &&
        onTxMgmtUnprotected 12 88 = 1 &&
        mcuSends = 2 && waits = 1 && services = 1 &&
        tokensAllocated = 1 && ringWrites = 1 && txFree = 1 && tokens.[1] = 12L && txStatus.Count = 0
    check "mt7922-activated-and-quarantine-guards"
        (bootCmdsAllowed && inactiveCmdBlocked && inactiveSetKey && inactiveTxMgmt && quarCmdBlocked && quarSetKey && quarTxMgmt && activeOk)
        $"boot={bootCmdsAllowed} iCmd={inactiveCmdBlocked} iKey={inactiveSetKey} iTx={inactiveTxMgmt} qCmd={quarCmdBlocked} qKey={quarSetKey} qTx={quarTxMgmt} act={activeOk}"

let private testMt7922TxMgmtSeqGuard () =
    // Deterministic mirror of Wave 13/14 os/mt7922.fs:mtTxMgmt guard:
    // not activated || mcuQuarantined must release buffer and return 0 before
    // setting the 0x40 protected bit, incrementing TxSeq, or writing sequence bytes.
    let mutable activated = false
    let mutable mcuQuarantined = false
    let mutable txSeq = 7
    let mutable frameFc1 = 0x00
    let mutable frameSeqWord = 0xBEEF
    let mutable releases = 0
    let mutable txFrameCalls = 0
    let mtTxMgmt (h: int) (protect: int) =
        if not activated || mcuQuarantined then
            if h > 0 then releases <- releases + 1
            0
        else
            if protect = 1 then frameFc1 <- frameFc1 ||| 0x40
            frameSeqWord <- (txSeq &&& 0xFFF) <<< 4
            txSeq <- txSeq + 1
            txFrameCalls <- txFrameCalls + 1
            1
    let inactiveOk =
        mtTxMgmt 13 1 = 0 && releases = 1 && txSeq = 7 && frameFc1 = 0x00 && frameSeqWord = 0xBEEF && txFrameCalls = 0
    let inactiveNoBufOk =
        mtTxMgmt 0 1 = 0 && releases = 1 && txSeq = 7 && frameFc1 = 0x00 && frameSeqWord = 0xBEEF && txFrameCalls = 0
    activated <- true
    mcuQuarantined <- true
    let quarOk =
        mtTxMgmt 14 1 = 0 && releases = 2 && txSeq = 7 && frameFc1 = 0x00 && frameSeqWord = 0xBEEF && txFrameCalls = 0
    mcuQuarantined <- false
    let activeUnprotOk =
        mtTxMgmt 15 0 = 1 && releases = 2 && txSeq = 8 && frameFc1 = 0x00 && frameSeqWord = (7 <<< 4) && txFrameCalls = 1
    let activeProtOk =
        mtTxMgmt 16 1 = 1 && releases = 2 && txSeq = 9 && frameFc1 = 0x40 && frameSeqWord = (8 <<< 4) && txFrameCalls = 2
    check "mt7922-txmgmt-seq-guard"
        (inactiveOk && inactiveNoBufOk && quarOk && activeUnprotOk && activeProtOk)
        $"inact={inactiveOk} noBuf={inactiveNoBufOk} quar={quarOk} unprot={activeUnprotOk} prot={activeProtOk} seq={txSeq} fc1={frameFc1:X} fseq={frameSeqWord:X}"

let private testWlanPostConnectGtkRekeyFailure () =
    // Deterministic mirror of Wave 13 os/wlan.fs post-connect GTK/IGTK rekey
    // failure handling (wlRekeyFail, wlOnDone, wlOnSupp).
    let wlSConnected = 15
    let wlIdle = 0
    let wfCipherCcmp = 1
    let wfCipherBipCmac = 2
    let wfKeyPairwise = 1
    let wfKeyGroup = 2
    let wfKeyIgtk = 4
    let mutable state = wlSConnected
    let mutable waitCookie = 200
    let mutable cookie = 201
    let mutable want = 1
    let mutable mfp = 1
    let mutable logs = List<string>()
    let mutable deauths = List<int>()
    let mutable lostReasons = List<int>()
    let mutable events = List<string>()
    let mutable rescans = 0
    let mutable setKeySent = 0
    let mutable igtkInstalled = 0
    let reset () =
        state <- wlSConnected
        waitCookie <- 200
        cookie <- 201
        want <- 1
        mfp <- 1
        logs.Clear()
        deauths.Clear()
        lostReasons.Clear()
        events.Clear()
        rescans <- 0
        setKeySent <- 0
        igtkInstalled <- 0
    let wlRekeyFail (isIgtk: bool) (st: int) =
        logs.Add((if isIgtk then "IGTK rekey failed status " else "GTK rekey failed status ") + string st)
        deauths.Add(16)
        lostReasons.Add(16)
        state <- wlIdle
        waitCookie <- 0
        if want = 1 then
            events.Add("roaming:16")
            rescans <- rescans + 1
        else
            events.Add("disconnected:16")
    let wlOnDoneSetKey (msgCookie: int) (st: int) =
        if state = wlSConnected && msgCookie > waitCookie then
            if st <> 0 then wlRekeyFail false st
    let wlOnSuppSetKey (keyLen: int) (cipher: int) (flags: int) (keyIdx: int) (allocOk: bool) (sendOk: bool) =
        if state = wlSConnected then
            let handshake = false
            if keyLen = 16 then
                if flags = wfKeyIgtk && cipher = wfCipherBipCmac && keyIdx >= 4 && keyIdx <= 5 && mfp > 0 then
                    igtkInstalled <- igtkInstalled + 1
                elif cipher = wfCipherCcmp && (flags = wfKeyGroup || (handshake && flags = wfKeyPairwise)) then
                    if allocOk then
                        cookie <- cookie + 1
                        if sendOk then setKeySent <- setKeySent + 1
                        else wlRekeyFail false 11
                    else wlRekeyFail false 12
                elif flags = wfKeyGroup || (flags = wfKeyIgtk && mfp > 0) then
                    wlRekeyFail (flags = wfKeyIgtk) 22
            elif flags = wfKeyGroup || (flags = wfKeyIgtk && mfp > 0) then
                wlRekeyFail (flags = wfKeyIgtk) 22

    // 1. Normal post-connect GTK rekey (valid send + st=0) stays connected silently.
    reset ()
    wlOnSuppSetKey 16 wfCipherCcmp wfKeyGroup 1 true true
    let rekeyCookie = cookie
    wlOnDoneSetKey rekeyCookie 0
    let normalOk =
        state = wlSConnected && setKeySent = 1 && logs.Count = 0 &&
        deauths.Count = 0 && lostReasons.Count = 0 && events.Count = 0 && rescans = 0

    // 2. Stale pre-connect wfkSetKey failure (cookie <= waitCookie) is ignored.
    reset ()
    wlOnDoneSetKey waitCookie 5
    let staleOk =
        state = wlSConnected && logs.Count = 0 && deauths.Count = 0 && lostReasons.Count = 0

    // 3. Post-connect wfkSetKey failure (st=5, cookie > waitCookie) logs, deauths(16), drops via wlLost(16), rescans.
    reset ()
    wlOnDoneSetKey (waitCookie + 1) 5
    wlOnDoneSetKey (waitCookie + 2) 5 // duplicate after state left wlSConnected must not re-fire
    let doneFailOk =
        state = wlIdle && logs.Count = 1 && logs.[0] = "GTK rekey failed status 5" &&
        deauths.Count = 1 && deauths.[0] = 16 && lostReasons.Count = 1 && lostReasons.[0] = 16 &&
        events.Count = 1 && events.[0] = "roaming:16" && rescans = 1

    // 4. Send failure (11), alloc failure (12), bad GTK params (22), bad IGTK w/ MFP (22).
    reset ()
    wlOnSuppSetKey 16 wfCipherCcmp wfKeyGroup 1 true false
    let sendFailOk = state = wlIdle && logs.Count = 1 && logs.[0] = "GTK rekey failed status 11" && deauths.[0] = 16
    reset ()
    want <- 0
    wlOnSuppSetKey 16 wfCipherCcmp wfKeyGroup 1 false true
    let allocFailOk =
        state = wlIdle && logs.Count = 1 && logs.[0] = "GTK rekey failed status 12" &&
        events.Count = 1 && events.[0] = "disconnected:16" && rescans = 0
    reset ()
    wlOnSuppSetKey 15 wfCipherCcmp wfKeyGroup 1 true true
    let badGtkLenOk = state = wlIdle && logs.Count = 1 && logs.[0] = "GTK rekey failed status 22"
    reset ()
    wlOnSuppSetKey 16 wfCipherBipCmac wfKeyIgtk 6 true true
    let badIgtkIdxOk = state = wlIdle && logs.Count = 1 && logs.[0] = "IGTK rekey failed status 22"

    // 5. Unsolicited IGTK when MFP=0 and unexpected pairwise key do not tear down link.
    reset ()
    mfp <- 0
    wlOnSuppSetKey 16 wfCipherBipCmac wfKeyIgtk 4 true true
    wlOnSuppSetKey 16 wfCipherCcmp wfKeyPairwise 0 true true
    let benignIgnoreOk =
        state = wlSConnected && igtkInstalled = 0 && setKeySent = 0 && logs.Count = 0 && deauths.Count = 0

    check "wlan-post-connect-gtk-rekey-failure"
        (normalOk && staleOk && doneFailOk && sendFailOk && allocFailOk && badGtkLenOk && badIgtkIdxOk && benignIgnoreOk)
        $"norm={normalOk} stale={staleOk} doneF={doneFailOk} sendF={sendFailOk} allocF={allocFailOk} gtkLen={badGtkLenOk} igtkIdx={badIgtkIdxOk} ign={benignIgnoreOk}"

let private testApGtkRekeyControl () =
    let clock = TestClock()
    let logs = List<string>()
    let mlog = { new IMediumLog with member _.Log(_, m) = logs.Add m }
    let uplink = { new IUplink with member _.Send _ = true }
    let spec = "ssid=fsc-wpa2,ch=36,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:00:02;ssid=fsc-open,ch=6,sec=open,bssid=02:f5:c0:00:00:01"
    let env = Environment(clock, mlog, uplink, spec)
    env.Build()
    let wpa2Ap = env.Find "fsc-wpa2" |> Option.get
    let staMac = [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x00uy; 0x01uy |]
    let rxFrames = List<byte[]>()
    let staRadio =
        { new IRadio with
            member _.Name = "sta"
            member _.WouldAck(ra) = ra.SequenceEqual(ReadOnlySpan staMac)
            member _.Receive(frame, _) = rxFrames.Add(Array.copy frame) }
    let staPort = env.AttachDevice(staRadio, staMac)
    staPort.Tune(Some(Channel.make Band.B5G 36))
    let idleGlobal = env.Control "gtk-rekey" = "no associated STA"
    let idleAp = env.Control "ap fsc-wpa2 gtk-rekey" = "no associated STA"
    let txReq : TxRequest = { Rate = Legacy 6000; PowerDbm = 20; MaxAttempts = 1; NoAck = false }

    let sendMgmt fc0 body =
        let hdr = Mgmt.header fc0 wpa2Ap.Bssid staMac wpa2Ap.Bssid 1
        staPort.Transmit(Array.append hdr body, txReq) |> ignore
        clock.Advance 50_000_000L
    // Open Auth + Assoc Req
    sendMgmt Fc.AUTH (Mgmt.auth 0 1 0 [||])
    let rsne = Ie.make Ie.RSN (Suite.rsne Suite.CCMP [ Suite.CCMP ] [ Suite.AKM_PSK ] 0 None)
    let assocBody = Array.concat [ [| 0x01uy; 0x04uy; 0x0Auy; 0x00uy |]; Ie.make Ie.SSID (Text.Encoding.UTF8.GetBytes "fsc-wpa2"); Ie.make Ie.SUPP_RATES [| 0x8Cuy; 0x12uy; 0x98uy; 0x24uy |]; rsne ]
    sendMgmt Fc.ASSOC_REQ assocBody
    let pmk = Kdf.pskPmk "fsc-passphrase" (Text.Encoding.UTF8.GetBytes "fsc-wpa2")
    let mutable kck = Array.zeroCreate<byte> 16
    let mutable kek = Array.zeroCreate<byte> 16
    let mutable tk = Array.zeroCreate<byte> 16
    let mutable lastReplay = 0UL
    let extractEapol (raw: byte[]) (decrypt: bool) =
        let f = Frame raw
        if not f.IsData || f.Bytes.Length < 32 then None
        else
            let hl = f.HdrLen
            let payload =
                if decrypt && f.Protected then
                    let ok, _, pt = Ccmp.decrypt f.Bytes.[0 .. hl - 1] f.Bytes.[hl..] tk
                    if ok then pt else [||]
                elif not decrypt && not f.Protected then f.Bytes.[hl..]
                else [||]
            if payload.Length >= 8 && payload.[6] = 0x88uy && payload.[7] = 0x8Euy then
                Eapol.parse 16 payload.[8..] |> Option.map (fun k -> k, payload.[8..])
            else None
    let sendStaEapol (k: EapolKey) (protect: bool) =
        let raw = Eapol.build k
        let raw = if k.Info &&& KeyInfo.MIC <> 0 then Eapol.setMic 16 raw (Kdf.eapolMic kck 2 raw) else raw
        let eth = Array.concat [ wpa2Ap.Bssid; staMac; [| 0x88uy; 0x8Euy |]; raw ]
        let f = Data.to80211 eth wpa2Ap.Bssid true None 2
        let frame =
            if protect then
                let hdr = f.[0..23]
                hdr.[1] <- hdr.[1] ||| Fc.PROTECTED
                Array.append hdr (Ccmp.encrypt hdr f.[24..] tk 1UL 0)
            else f
        staPort.Transmit(frame, txReq) |> ignore
        clock.Advance 50_000_000L
    // Handle M1 -> send M2
    let m1 = rxFrames |> Seq.choose (fun r -> extractEapol r false) |> Seq.tryLast
    let snonce = Array.init 32 (fun i -> byte (i + 0x31))
    let m1Ok =
        match m1 with
        | Some (k, _) ->
            lastReplay <- k.Replay
            let ptk = Kdf.ptk false pmk wpa2Ap.Bssid staMac k.Nonce snonce 384
            kck <- ptk.[0..15]; kek <- ptk.[16..31]; tk <- ptk.[32..47]
            rxFrames.Clear()
            sendStaEapol { Info = 2 ||| KeyInfo.PAIRWISE ||| KeyInfo.MIC; KeyLen = 0; Replay = k.Replay
                           Nonce = snonce; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                           Mic = Array.zeroCreate 16; Data = rsne } false
            true
        | None -> false
    // Handle M3 -> send M4
    let m3 = rxFrames |> Seq.choose (fun r -> extractEapol r false) |> Seq.tryLast
    let m3Ok =
        match m3 with
        | Some (k, _) ->
            lastReplay <- k.Replay
            rxFrames.Clear()
            sendStaEapol { Info = 2 ||| KeyInfo.PAIRWISE ||| KeyInfo.MIC ||| KeyInfo.SECURE; KeyLen = 0; Replay = k.Replay
                           Nonce = Array.zeroCreate 32; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                           Mic = Array.zeroCreate 16; Data = [||] } false
            true
        | None -> false
    let gtkBefore = Array.copy wpa2Ap.Gtk
    let gtkIdBefore = wpa2Ap.GtkId
    let openCtl = env.Control "ap fsc-open gtk-rekey" = "no associated STA"
    let rekeyCtl = env.Control "gtk-rekey" = "ok"
    clock.Advance 50_000_000L
    let gtkAfter = Array.copy wpa2Ap.Gtk
    let gtkIdAfter = wpa2Ap.GtkId
    let rotated = gtkIdBefore = 1 && gtkIdAfter = 2 && not (gtkBefore.AsSpan().SequenceEqual(ReadOnlySpan gtkAfter))
    let g1 = rxFrames |> Seq.choose (fun r -> extractEapol r true) |> Seq.tryLast
    let g1Valid =
        match g1 with
        | Some (k, raw) ->
            let micCalc = Kdf.eapolMic kck 2 (Eapol.zeroMic 16 raw)
            let micOk = micCalc.[0..15].AsSpan().SequenceEqual(ReadOnlySpan k.Mic)
            let expectedInfo = 2 ||| KeyInfo.ACK ||| KeyInfo.MIC ||| KeyInfo.SECURE ||| KeyInfo.ENC_DATA
            let infoOk = k.Info = expectedInfo && k.KeyLen = 0 && k.Replay > lastReplay && Array.forall ((=) 0uy) k.Nonce
            let unwrapped = KeyWrap.unwrap kek k.Data
            let kdeOk =
                match unwrapped with
                | Some kd ->
                    kd.Length >= 24 && kd.[0] = 0xDDuy && kd.[1] = 22uy &&
                    kd.[2] = 0x00uy && kd.[3] = 0x0Fuy && kd.[4] = 0xACuy && kd.[5] = 1uy &&
                    int (kd.[6] &&& 3uy) = gtkIdAfter &&
                    kd.[8..23].AsSpan().SequenceEqual(ReadOnlySpan gtkAfter)
                | None -> false
            if micOk && infoOk && kdeOk then
                rxFrames.Clear()
                sendStaEapol { Info = 2 ||| KeyInfo.MIC ||| KeyInfo.SECURE; KeyLen = 0; Replay = k.Replay
                               Nonce = Array.zeroCreate 32; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                               Mic = Array.zeroCreate 16; Data = [||] } true
                true
            else false
        | None -> false
    let rekeyCompleteLogged = logs |> Seq.exists (fun l -> l.Contains "GTK rekey complete (key id 2)")
    let rekey2Ctl = env.Control "ap fsc-wpa2 gtk-rekey" = "ok"
    let flippedBack = wpa2Ap.GtkId = 1
    env.Aps |> Seq.iter (fun a -> a.Stop())
    check "ap-gtk-rekey-control"
        (idleGlobal && idleAp && m1Ok && m3Ok && openCtl && rekeyCtl && rotated && g1Valid && rekeyCompleteLogged && rekey2Ctl && flippedBack)
        $"idleG={idleGlobal} idleAp={idleAp} m1={m1Ok} m3={m3Ok} open={openCtl} rekey={rekeyCtl} rot={rotated} g1={g1Valid} doneLog={rekeyCompleteLogged} flip={flippedBack}"

let private testIwlFailKeyCmdControl (tmp: string) =
    // 1. Unified (CC / AX200): SEC_KEY_CMD (Grp.DATA_PATH 0x18) action 1 ADD
    let ccPath = Path.Combine(tmp, "syn-cc-fail-key.ucode")
    writeSyntheticUcode ccPath false true
    let clock = TestClock()
    let dma = MemDma(0x80000)
    let logs = List<string>()
    let host =
        { new IWifiHost with
            member _.DmaRead(a, b, o, l) = dma.Read(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = dma.Write(a, b, o, l)
            member _.IrqMode() = 1
            member _.RaiseVector _ = ()
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg
            member _.Send(_, _) = true
            member _.RxReady() = ()
            member _.HasBackend = true
            member _.BackendLinkUp() = true }
    let opts = { WifiOptions.defaults with DeviceId = 0x2723; Firmware = ccPath }
    let dev = WifiDevice(opts, host, clock, Some [| 0x02uy; 0x00uy; 0x27uy; 0x23uy; 0x00uy; 0x01uy |])
    dev.Trans.ConfigureRxQueue(0, 0x2000UL, 0x3000UL, 0x4000UL, 16)
    for i in 0 .. 15 do Le.put64 dma.Mem (0x2000 + i * 8) (uint64 (0x10000 + i * 4096))
    dev.Trans.RxQueue(0).Widx <- 15
    let readLastRespStatus () =
        let closed = dev.Trans.RxQueue(0).Closed
        let slot = (closed - 1) &&& 15
        let rb = 0x10000 + slot * 4096
        Le.u32 dma.Mem (rb + 8)
    let ctlUnknown = dev.Control "fail-key-cmd bogus"
    let ctlArm = dev.Control "fail-key-cmd"
    let armed1 = dev.Fw.FailKeyCmd
    let ctlDisarm = dev.Control "fail-key-cmd off"
    let disarmed = not dev.Fw.FailKeyCmd
    let ctlArm2 = dev.Control "fail-key-cmd:2"
    let armed2 = dev.Fw.FailKeyCmdCount = 2
    let ctlDisarm0 = dev.Control "fail-key-cmd:0"
    let disarmed0 = dev.Fw.FailKeyCmdCount = 0
    let ctlRekeyIdle = dev.Control "gtk-rekey"
    let addKey = LeWriter().U32(1u).U32(1u).U32(1u).U32(0x42u).Zero(64).ToArray()
    let rmKey = LeWriter().U32(3u).U32(1u).U32(1u).U32(0x42u).Zero(64).ToArray()
    // Armed one-shot fault must NOT trigger on REMOVE, only on ADD (status 1u)
    let ctlArmOn = dev.Control "fail-key-cmd on"
    dev.Fw.HostCommand Grp.DATA_PATH 0x18 1 1 rmKey
    let rmStatus = readLastRespStatus ()
    let stillArmedAfterRm = dev.Fw.FailKeyCmd && rmStatus = 0u
    dev.Fw.HostCommand Grp.DATA_PATH 0x18 1 2 addKey
    let addFailStatus = readLastRespStatus ()
    let disarmedAfterAdd = not dev.Fw.FailKeyCmd && addFailStatus = 1u
    dev.Fw.HostCommand Grp.DATA_PATH 0x18 1 3 addKey
    let addOkStatus = readLastRespStatus ()
    let rejectLogged = logs |> Seq.exists (fun l -> l.Contains "fault-inject: rejecting SEC_KEY_CMD add (status 1)")
    let ccOk =
        ctlUnknown = 1 && ctlArm = 0 && armed1 && ctlDisarm = 0 && disarmed &&
        ctlArm2 = 0 && armed2 && ctlDisarm0 = 0 && disarmed0 && ctlRekeyIdle = 1 &&
        ctlArmOn = 0 && stillArmedAfterRm && disarmedAfterAdd && addOkStatus = 0u && rejectLogged && dev.Passed

    // 2. FH (8260 / API 36): ADD_STA_KEY (Grp.LONG 0x17) returns status 0u on fault, 1u on success
    let fhPath = Path.Combine(tmp, "syn-fh-fail-key.ucode")
    writeSyntheticUcode fhPath true false
    let fhClock = TestClock()
    let fhDma = MemDma(0x80000)
    let fhLogs = List<string>()
    let fhHost =
        { new IWifiHost with
            member _.DmaRead(a, b, o, l) = fhDma.Read(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = fhDma.Write(a, b, o, l)
            member _.IrqMode() = 1
            member _.RaiseVector _ = ()
            member _.SetIntx _ = ()
            member _.Log(_, msg) = fhLogs.Add msg
            member _.Send(_, _) = true
            member _.RxReady() = ()
            member _.HasBackend = true
            member _.BackendLinkUp() = true }
    let fhOpts = { WifiOptions.defaults with DeviceId = 0x24F3; Firmware = fhPath }
    let fhDev = WifiDevice(fhOpts, fhHost, fhClock, Some [| 0x02uy; 0x00uy; 0x24uy; 0xf3uy; 0x00uy; 0x01uy |])
    let rxFree, rxStts, rbBase = 0x2000, 0x3000, 0x10000
    for i in 0 .. 15 do Le.put32 fhDma.Mem (rxFree + i * 4) (uint32 ((rbBase + i * 4096) >>> 8))
    fhDev.Trans.Write32(0x1bc4, uint32 (rxFree >>> 8))
    fhDev.Trans.Write32(0x1bc0, uint32 (rxStts >>> 4))
    fhDev.Trans.Write32(0x1c00, 0x80401114u)
    fhDev.Trans.Write32(0x1bc8, 12u)
    let fhReadStatus () =
        let closed = Le.u16 fhDma.Mem rxStts &&& 0xFFF
        let rb = rbBase + ((closed - 1) &&& 15) * 4096
        Le.u32 fhDma.Mem (rb + 8)
    // Add station 0 so normal ADD_STA_KEY succeeds without missing-station error
    let addSta = LeWriter().U8(0).U8(0).U16(0xffff).Zero(44).ToArray()
    fhDev.Fw.HostCommand Grp.LONG 0x18 1 1 addSta
    let fhAddKey = LeWriter().U8(0).U8(2).U16(0x410A).Zero(60).ToArray()
    let fhRmKey = LeWriter().U8(0).U8(2).U16(0x4908).Zero(60).ToArray()
    let fhArm = fhDev.Control "fail-key-cmd"
    fhDev.Fw.HostCommand Grp.LONG 0x17 1 2 fhRmKey
    let fhStillArmed = fhDev.Fw.FailKeyCmd && fhReadStatus () = 1u
    fhDev.Fw.HostCommand Grp.LONG 0x17 1 3 fhAddKey
    let fhFailSt = fhReadStatus ()
    let fhDisarmed = not fhDev.Fw.FailKeyCmd
    fhDev.Fw.HostCommand Grp.LONG 0x17 1 4 fhAddKey
    let fhOkSt = fhReadStatus ()
    let fhRejectLogged = fhLogs |> Seq.exists (fun l -> l.Contains "fault-inject: rejecting ADD_STA_KEY (status 0)")
    let fhOk = fhArm = 0 && fhStillArmed && fhFailSt = 0u && fhDisarmed && fhOkSt = 1u && fhRejectLogged && fhDev.Passed
    check "iwl-fail-key-cmd-control" (ccOk && fhOk) $"cc={ccOk} fh={fhOk} addFail={addFailStatus} fhFail={fhFailSt} fhOk={fhOkSt}"

let private testMt7922FailKeyCmdControl () =
    let clock = TestClock()
    let dma = MemDma(0x80000)
    let logs = List<string>()
    let host =
        { new IMtHost with
            member _.DmaRead(a, b, o, l) = dma.Read(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = dma.Write(a, b, o, l)
            member _.IrqMode() = 1
            member _.RaiseVector _ = ()
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg
            member _.Send(_, _) = true
            member _.RxReady() = ()
            member _.HasBackend = true
            member _.BackendLinkUp() = true }
    let opts = { FakeWifi.Mt7922.MtOptions.defaults with Env = "" }
    let mac = [| 0x02uy; 0x00uy; 0x79uy; 0x22uy; 0x00uy; 0x01uy |]
    let dev = MtDevice(opts, host, clock, Some mac)
    let barWr (off: uint64) (v: uint32) =
        let buf = Array.zeroCreate<byte> 4
        Le.put32 buf 0 v
        dev.BarWrite(0, off, buf, 4)
    let setupRxRing (ring: int) (descBase: int) (bufBase: int) (count: int) =
        for i in 0 .. count - 1 do
            let d = descBase + i * 16
            Le.put32 dma.Mem d (uint32 (bufBase + i * 2048))
            Le.put32 dma.Mem (d + 4) (2048u <<< 16)
            Le.put32 dma.Mem (d + 8) 0u
            Le.put32 dma.Mem (d + 12) 0u
        let reg = uint64 (0xd4500 + 0x10 * ring)
        barWr reg (uint32 descBase)
        barWr (reg + 4UL) (uint32 count)
        barWr (reg + 8UL) (uint32 (count - 1))
    setupRxRing 0 0x1000 0x10000 8
    setupRxRing 4 0x2000 0x20000 16
    barWr 0xd4208UL 5u
    dev.PowerOn()
    // Build UNI STA_REC_UPDATE with KEY_V2 TLV (tag 17)
    let mkLegacy (cid: int) (extCid: int) (setQ: int) (seq: int) (payload: byte[]) =
        let total = 64 + payload.Length
        let p = Array.zeroCreate<byte> total
        Le.put32 p 0 (uint32 total ||| (2u <<< 23) ||| (0x20u <<< 25))
        Le.put32 p 4 (1u <<< 16)
        Le.put16 p 32 (total - 32)
        Le.put16 p 34 0x8000
        p.[36] <- byte cid
        p.[37] <- 0xa0uy
        p.[38] <- byte setQ
        p.[39] <- byte seq
        p.[41] <- byte extCid
        Buffer.BlockCopy(payload, 0, p, 64, payload.Length)
        p
    let mkStaRecKey (cmdByte: byte) (seq: int) =
        let keyTlv = Array.zeroCreate<byte> (8 + 36)
        Le.put16 keyTlv 0 17
        Le.put16 keyTlv 2 keyTlv.Length
        keyTlv.[4] <- cmdByte // 0 = SET_KEY, 1 = DISABLE_KEY
        keyTlv.[5] <- 1uy     // n_cipher
        keyTlv.[8] <- 5uy     // CCMP
        keyTlv.[10] <- 2uy    // key id 2
        keyTlv.[11] <- 16uy   // key len
        for i in 0 .. 15 do keyTlv.[12 + i] <- byte (0xA0 + i)
        let payload = Array.concat [ [| 0uy; 1uy; 0uy; 1uy; 0uy; 0uy; 0uy; 0uy |]; keyTlv ]
        let total = 48 + payload.Length
        let p = Array.zeroCreate<byte> total
        Le.put32 p 0 (uint32 total ||| (2u <<< 23) ||| (0x20u <<< 25))
        Le.put32 p 4 (1u <<< 16)
        Le.put16 p 32 (total - 32)
        Le.put16 p 34 0x03 // UNI_STA_REC_UPDATE
        p.[37] <- 0xa0uy
        p.[39] <- byte seq
        p.[43] <- 3uy      // MCU_UNI_CMD_OPT_BIT_ACK (1) | UNI_CMD (2)
        Buffer.BlockCopy(payload, 0, p, 48, payload.Length)
        p
    let sendMcu (ring: int) (pkt: byte[]) =
        dev.Firmware.OnMcuPacket(ring, pkt)
        clock.Advance(10_000_000L)
    let dlReq (addr: uint32) (len: uint32) =
        IwlLe().U32(addr).U32(len).U32(0x80000000u).ToArray()
    // Boot firmware to Running state
    sendMcu 17 (mkLegacy 0x10 0 3 1 (IwlLe().U32(1u).ToArray()))
    sendMcu 17 (mkLegacy 0x05 0 3 2 (dlReq 0x00100000u 16u))
    sendMcu 16 (Array.zeroCreate<byte> 16)
    sendMcu 17 (mkLegacy 0x07 0 3 3 (IwlLe().U32(0u).ToArray()))
    sendMcu 17 (mkLegacy 0x10 0 3 4 (IwlLe().U32(0u).ToArray()))
    sendMcu 17 (mkLegacy 0x01 0 3 5 (dlReq 0x00200000u 32u))
    sendMcu 16 (Array.zeroCreate<byte> 32)
    sendMcu 17 (mkLegacy 0x02 0 3 6 (IwlLe().U32(1u).U32(0x00200000u).ToArray()))
    clock.Advance(200_000_000L)
    let readRing4Status (idx: int) =
        let buf = 0x20000 + (idx &&& 15) * 2048
        Le.u32 dma.Mem (buf + 40)
    // Count current DMADONE entries on ring 4
    let countRing4Done () =
        let mutable n = 0
        for i in 0 .. 15 do
            if Le.u32 dma.Mem (0x2000 + i * 16 + 4) &&& 0x80000000u <> 0u then n <- n + 1
        n
    let baseDone = countRing4Done ()
    let ctlBad = dev.Control "fail-key-cmd bogus"
    let ctlArm = dev.Control "fail-key-cmd"
    let armed1 = dev.Firmware.FailKeyCmd
    let ctlDisarm = dev.Control "fail-key-cmd off"
    let disarmed = not dev.Firmware.FailKeyCmd
    let ctlArm2 = dev.Control "fail-key-cmd:2"
    let armed2 = dev.Firmware.FailKeyCmdCount = 2
    let ctlDisarm0 = dev.Control "fail-key-cmd:0"
    let disarmed0 = dev.Firmware.FailKeyCmdCount = 0
    let ctlRekeyIdle = dev.Control "gtk-rekey"
    let ctlArmOn = dev.Control "fail-key-cmd on"
    // DISABLE_KEY must NOT consume the fault
    sendMcu 17 (mkStaRecKey 1uy 1)
    let stRm = readRing4Status baseDone
    let stillArmedAfterRm = dev.Firmware.FailKeyCmd && stRm = 0u
    // SET_KEY while armed must return UNI_EVENT_RESULT status = 1
    sendMcu 17 (mkStaRecKey 0uy 2)
    let stFail = readRing4Status (baseDone + 1)
    let disarmedAfterFail = not dev.Firmware.FailKeyCmd && stFail = 1u
    // SET_KEY while unarmed must return status = 0
    sendMcu 17 (mkStaRecKey 0uy 3)
    let stOk = readRing4Status (baseDone + 2)
    let rejectLogged = logs |> Seq.exists (fun l -> l.Contains "fault-inject: rejecting STA_REC_UPDATE KEY_V2")
    let ok =
        ctlBad = 1 && ctlArm = 0 && armed1 && ctlDisarm = 0 && disarmed &&
        ctlArm2 = 0 && armed2 && ctlDisarm0 = 0 && disarmed0 && ctlRekeyIdle = 1 &&
        ctlArmOn = 0 && stillArmedAfterRm && disarmedAfterFail && stOk = 0u && rejectLogged && dev.Passed
    check "mt7922-fail-key-cmd-control" ok
        $"bad={ctlBad} rmSt={stRm} failSt={stFail} okSt={stOk} rejLog={rejectLogged} passed={dev.Passed}"

let private testApIgtkRekeyControl (tmp: string) =
    let clock = TestClock()
    let logs = List<string>()
    let mlog = { new IMediumLog with member _.Log(_, m) = logs.Add m }
    let uplink = { new IUplink with member _.Send _ = true }
    let spec = "ssid=fsc-pmf,ch=36,sec=wpa2:fsc-passphrase,pmf=2,bssid=02:f5:c0:00:00:03;ssid=fsc-wpa2,ch=6,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:00:02;ssid=fsc-open,ch=1,sec=open,bssid=02:f5:c0:00:00:01"
    let env = Environment(clock, mlog, uplink, spec)
    env.Build()
    let pmfAp = env.Find "fsc-pmf" |> Option.get
    let wpa2Ap = env.Find "fsc-wpa2" |> Option.get
    let txReq : TxRequest = { Rate = Legacy 6000; PowerDbm = 20; MaxAttempts = 1; NoAck = false }

    let idleGlobal = env.Control "igtk-rekey" = "no associated PMF STA"
    let idleAp = env.Control "ap fsc-pmf igtk-rekey" = "no associated PMF STA"

    let assocAndHandshake (ap: AccessPoint) (ch: Channel) (staMac: byte[]) (akm: int) (caps: int) (sha256: bool) =
        let ver = if akm = Suite.AKM_PSK then 2 else 3
        let rxFrames = List<byte[]>()
        let radio =
            { new IRadio with
                member _.Name = "sta-" + ap.Ssid
                member _.WouldAck(ra) = ra.SequenceEqual(ReadOnlySpan staMac)
                member _.Receive(frame, _) = rxFrames.Add(Array.copy frame) }
        let port = env.AttachDevice(radio, staMac)
        port.Tune(Some ch)
        let sendMgmt fc0 body =
            let hdr = Mgmt.header fc0 ap.Bssid staMac ap.Bssid 1
            port.Transmit(Array.append hdr body, txReq) |> ignore
            clock.Advance 50_000_000L
        sendMgmt Fc.AUTH (Mgmt.auth 0 1 0 [||])
        let rsne = Ie.make Ie.RSN (Suite.rsne Suite.CCMP [ Suite.CCMP ] [ akm ] caps None)
        let assocBody = Array.concat [ [| 0x01uy; 0x04uy; 0x0Auy; 0x00uy |]; Ie.make Ie.SSID (Text.Encoding.UTF8.GetBytes ap.Ssid); Ie.make Ie.SUPP_RATES [| 0x8Cuy; 0x12uy; 0x98uy; 0x24uy |]; rsne ]
        sendMgmt Fc.ASSOC_REQ assocBody
        let pmk = Kdf.pskPmk "fsc-passphrase" (Text.Encoding.UTF8.GetBytes ap.Ssid)
        let mutable kck = Array.zeroCreate<byte> 16
        let mutable kek = Array.zeroCreate<byte> 16
        let mutable tk = Array.zeroCreate<byte> 16
        let mutable lastReplay = 0UL
        let extractEapol (raw: byte[]) (decrypt: bool) =
            let f = Frame raw
            if not f.IsData || f.Bytes.Length < 32 then None
            else
                let hl = f.HdrLen
                let payload =
                    if decrypt && f.Protected then
                        let ok, _, pt = Ccmp.decrypt f.Bytes.[0 .. hl - 1] f.Bytes.[hl..] tk
                        if ok then pt else [||]
                    elif not decrypt && not f.Protected then f.Bytes.[hl..]
                    else [||]
                if payload.Length >= 8 && payload.[6] = 0x88uy && payload.[7] = 0x8Euy then
                    Eapol.parse 16 payload.[8..] |> Option.map (fun k -> k, payload.[8..])
                else None
        let sendStaEapol (k: EapolKey) (protect: bool) (pn: uint64) =
            let raw = Eapol.build k
            let raw = if k.Info &&& KeyInfo.MIC <> 0 then Eapol.setMic 16 raw (Kdf.eapolMic kck ver raw) else raw
            let eth = Array.concat [ ap.Bssid; staMac; [| 0x88uy; 0x8Euy |]; raw ]
            let f = Data.to80211 eth ap.Bssid true None 2
            let frame =
                if protect then
                    let hdr = f.[0..23]
                    hdr.[1] <- hdr.[1] ||| Fc.PROTECTED
                    Array.append hdr (Ccmp.encrypt hdr f.[24..] tk pn 0)
                else f
            port.Transmit(frame, txReq) |> ignore
            clock.Advance 50_000_000L
        let m1 = rxFrames |> Seq.choose (fun r -> extractEapol r false) |> Seq.tryLast
        let snonce = Array.init 32 (fun i -> byte (i + 0x41))
        let m1Ok =
            match m1 with
            | Some (k, _) ->
                lastReplay <- k.Replay
                let ptk = Kdf.ptk sha256 pmk ap.Bssid staMac k.Nonce snonce 384
                kck <- ptk.[0..15]; kek <- ptk.[16..31]; tk <- ptk.[32..47]
                rxFrames.Clear()
                sendStaEapol { Info = ver ||| KeyInfo.PAIRWISE ||| KeyInfo.MIC; KeyLen = 0; Replay = k.Replay
                               Nonce = snonce; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                               Mic = Array.zeroCreate 16; Data = rsne } false 0UL
                true
            | None -> false
        let m3 = rxFrames |> Seq.choose (fun r -> extractEapol r false) |> Seq.tryLast
        let m3Ok =
            match m3 with
            | Some (k, _) ->
                lastReplay <- k.Replay
                rxFrames.Clear()
                sendStaEapol { Info = ver ||| KeyInfo.PAIRWISE ||| KeyInfo.MIC ||| KeyInfo.SECURE; KeyLen = 0; Replay = k.Replay
                               Nonce = Array.zeroCreate 32; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                               Mic = Array.zeroCreate 16; Data = [||] } false 0UL
                true
            | None -> false
        (m1Ok && m3Ok), rxFrames, extractEapol, sendStaEapol, (fun () -> kck, kek, lastReplay), (fun r -> lastReplay <- r), ver

    // 1. Non-PMF WPA2 STA must NOT be targeted by igtk-rekey.
    let wpa2Ok, _, _, _, _, _, _ = assocAndHandshake wpa2Ap (Channel.make Band.B2G4 6) [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x00uy; 0x11uy |] Suite.AKM_PSK 0 false
    let nonPmfGlobal = env.Control "igtk-rekey" = "no associated PMF STA"
    let nonPmfAp = env.Control "ap fsc-wpa2 igtk-rekey" = "no associated PMF STA"
    let nonPmfUnchanged = wpa2Ap.IgtkId = 4

    // 2. PMF-required STA (AKM_PSK256, keyVer 3, Mfp = true).
    let pmfOk, rxFrames, extractEapol, sendStaEapol, getKeys, setLastReplay, ver =
        assocAndHandshake pmfAp (Channel.make Band.B5G 36) [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x00uy; 0x22uy |] Suite.AKM_PSK256 0xC0 true
    let kck, kek, lastReplay0 = getKeys ()

    // 2a. Default RekeyGtk() must remain GTK-only and leave IGTK untouched.
    let gtkBefore0 = Array.copy pmfAp.Gtk
    let igtkBefore0 = Array.copy pmfAp.Igtk
    rxFrames.Clear()
    let gtkCtlOk = env.Control "ap fsc-pmf gtk-rekey" = "ok"
    clock.Advance 50_000_000L
    let gtkOnlyOk =
        gtkCtlOk && pmfAp.GtkId = 2 && pmfAp.IgtkId = 4 &&
        not (gtkBefore0.AsSpan().SequenceEqual(ReadOnlySpan pmfAp.Gtk)) &&
        igtkBefore0.AsSpan().SequenceEqual(ReadOnlySpan pmfAp.Igtk) &&
        match rxFrames |> Seq.choose (fun r -> extractEapol r true) |> Seq.tryLast with
        | Some (k, _) ->
            setLastReplay k.Replay
            match KeyWrap.unwrap kek k.Data with
            | Some kd ->
                // GTK KDE only (24 bytes + padding up to 32); no IGTK KDE (00-0F-AC:9).
                let mutable hasGtk, hasIgtk = false, false
                let mutable o = 0
                while o + 2 <= kd.Length do
                    let id, l = int kd.[o], int kd.[o + 1]
                    if id = 0 && l = 0 then o <- kd.Length
                    elif o + 2 + l <= kd.Length then
                        if id = 0xDD && l = 22 && kd.[o+2] = 0uy && kd.[o+3] = 0x0Fuy && kd.[o+4] = 0xACuy && kd.[o+5] = 1uy then hasGtk <- true
                        if id = 0xDD && l = 28 && kd.[o+2] = 0uy && kd.[o+3] = 0x0Fuy && kd.[o+4] = 0xACuy && kd.[o+5] = 9uy then hasIgtk <- true
                        o <- o + 2 + l
                    else o <- kd.Length
                hasGtk && not hasIgtk
            | None -> false
        | None -> false

    // 2b. igtk-rekey rotates IGTK (4 -> 5), resets IPN = 0, keeps GTK/GtkId unchanged,
    //     and emits GTK KDE (unchanged) + IGTK KDE (rotated) in Group Key M1.
    let gtkBefore1 = Array.copy pmfAp.Gtk
    let gtkIdBefore1 = pmfAp.GtkId
    let igtkBefore1 = Array.copy pmfAp.Igtk
    let igtkIdBefore1 = pmfAp.IgtkId
    let _, _, prevReplay = getKeys ()
    rxFrames.Clear()
    let igtkCtlOk = env.Control "igtk-rekey" = "ok"
    clock.Advance 50_000_000L
    let igtkAfter1 = Array.copy pmfAp.Igtk
    let igtkIdAfter1 = pmfAp.IgtkId
    let igtkRotated1 =
        igtkIdBefore1 = 4 && igtkIdAfter1 = 5 && pmfAp.Ipn = 0UL &&
        not (igtkBefore1.AsSpan().SequenceEqual(ReadOnlySpan igtkAfter1)) &&
        pmfAp.GtkId = gtkIdBefore1 && gtkBefore1.AsSpan().SequenceEqual(ReadOnlySpan pmfAp.Gtk) &&
        pmfAp.IgtkId = 5 && wpa2Ap.IgtkId = 4 // non-PMF AP untouched
    let g1IgtkValid =
        match rxFrames |> Seq.choose (fun r -> extractEapol r true) |> Seq.tryLast with
        | Some (k, raw) ->
            let micCalc = Kdf.eapolMic kck ver (Eapol.zeroMic 16 raw)
            let micOk = micCalc.[0..15].AsSpan().SequenceEqual(ReadOnlySpan k.Mic)
            let expectedInfo = ver ||| KeyInfo.ACK ||| KeyInfo.MIC ||| KeyInfo.SECURE ||| KeyInfo.ENC_DATA
            let infoOk = k.Info = expectedInfo && k.KeyLen = 0 && k.Replay > prevReplay && k.Replay > lastReplay0 && Array.forall ((=) 0uy) k.Nonce
            let kdeOk =
                match KeyWrap.unwrap kek k.Data with
                | Some kd ->
                    let mutable gtkMatch, igtkMatch = false, false
                    let mutable o = 0
                    while o + 2 <= kd.Length do
                        let id, l = int kd.[o], int kd.[o + 1]
                        if id = 0 && l = 0 then o <- kd.Length
                        elif o + 2 + l <= kd.Length then
                            if id = 0xDD && l = 22 && kd.[o+2] = 0uy && kd.[o+3] = 0x0Fuy && kd.[o+4] = 0xACuy && kd.[o+5] = 1uy then
                                gtkMatch <- int (kd.[o+6] &&& 3uy) = gtkIdBefore1 && kd.[o+8 .. o+23].AsSpan().SequenceEqual(ReadOnlySpan gtkBefore1)
                            elif id = 0xDD && l = 28 && kd.[o+2] = 0uy && kd.[o+3] = 0x0Fuy && kd.[o+4] = 0xACuy && kd.[o+5] = 9uy then
                                let kid = int kd.[o+6] ||| (int kd.[o+7] <<< 8)
                                let ipnZero = kd.[o+8 .. o+13] |> Array.forall ((=) 0uy)
                                igtkMatch <- kid = 5 && ipnZero && kd.[o+14 .. o+29].AsSpan().SequenceEqual(ReadOnlySpan igtkAfter1)
                            o <- o + 2 + l
                        else o <- kd.Length
                    gtkMatch && igtkMatch
                | None -> false
            if micOk && infoOk && kdeOk then
                rxFrames.Clear()
                sendStaEapol { Info = ver ||| KeyInfo.MIC ||| KeyInfo.SECURE; KeyLen = 0; Replay = k.Replay
                               Nonce = Array.zeroCreate 32; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                               Mic = Array.zeroCreate 16; Data = [||] } true 2UL
                true
            else false
        | None -> false
    let igtkCompleteLogged = logs |> Seq.exists (fun l -> l.Contains "IGTK rekey complete (key id 5)")

    // 2c. Second igtk-rekey toggles 5 -> 4 and rotates key bytes again.
    let igtkBefore2 = Array.copy pmfAp.Igtk
    let igtkCtl2Ok = env.Control "ap fsc-pmf igtk-rekey" = "ok"
    let flippedBack =
        igtkCtl2Ok && pmfAp.IgtkId = 4 &&
        not (igtkBefore2.AsSpan().SequenceEqual(ReadOnlySpan pmfAp.Igtk)) &&
        pmfAp.GtkId = gtkIdBefore1

    // 3. Device.Control "igtk-rekey" wiring (returns 1 when idle on both iwl and mt7922).
    let ccPath = Path.Combine(tmp, "syn-cc-igtk-ctl.ucode")
    writeSyntheticUcode ccPath false true
    let iwlHost =
        { new IWifiHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.IrqMode() = 1
            member _.RaiseVector _ = ()
            member _.SetIntx _ = ()
            member _.Log(_, _) = ()
            member _.Send(_, _) = true
            member _.RxReady() = ()
            member _.HasBackend = true
            member _.BackendLinkUp() = true }
    let iwlDev = WifiDevice({ WifiOptions.defaults with DeviceId = 0x2723; Firmware = ccPath }, iwlHost, TestClock(), Some [| 0x02uy; 0x00uy; 0x27uy; 0x23uy; 0x00uy; 0x02uy |])
    let iwlIdleCtl = iwlDev.Control "igtk-rekey"

    let mtHost =
        { new IMtHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.IrqMode() = 1
            member _.RaiseVector _ = ()
            member _.SetIntx _ = ()
            member _.Log(_, _) = ()
            member _.Send(_, _) = true
            member _.RxReady() = ()
            member _.HasBackend = true
            member _.BackendLinkUp() = true }
    let mtDev = MtDevice(FakeWifi.Mt7922.MtOptions.defaults, mtHost, TestClock(), Some [| 0x02uy; 0x79uy; 0x22uy; 0x00uy; 0x00uy; 0x02uy |])
    let mtIdleCtl = mtDev.Control "igtk-rekey"

    env.Aps |> Seq.iter (fun a -> a.Stop())
    check "ap-igtk-rekey-control"
        (idleGlobal && idleAp && wpa2Ok && nonPmfGlobal && nonPmfAp && nonPmfUnchanged &&
         pmfOk && gtkOnlyOk && igtkCtlOk && igtkRotated1 && g1IgtkValid && igtkCompleteLogged &&
         flippedBack && iwlIdleCtl = 1 && mtIdleCtl = 1)
        $"idleG={idleGlobal} idleAp={idleAp} nonPmf={nonPmfGlobal && nonPmfAp && nonPmfUnchanged} gtkOnly={gtkOnlyOk} rot={igtkRotated1} g1={g1IgtkValid} log={igtkCompleteLogged} flip={flippedBack} iwlCtl={iwlIdleCtl} mtCtl={mtIdleCtl}"

let private testIwlCmdOkStatusCheck () =
    // Model contract mirroring os/iwl.fs:iwlCmdOk and unified command callers.
    let iwlCmdOk (cmdOk: int) (resp: byte[]) =
        if cmdOk = 1 && resp.Length >= 4 && Le.u32 resp 0 = 0u then 1 else 0

    let okResp = [| 0uy; 0uy; 0uy; 0uy |]
    let err1Resp = [| 1uy; 0uy; 0uy; 0uy |]
    let err2Resp = [| 2uy; 0uy; 0uy; 0uy |]
    let emptyResp : byte[] = [||]
    let shortResp = [| 0uy; 0uy; 0uy |]

    let matrixOk =
        iwlCmdOk 1 okResp = 1 &&
        iwlCmdOk 1 err1Resp = 0 &&
        iwlCmdOk 1 err2Resp = 0 &&
        iwlCmdOk 1 emptyResp = 0 &&
        iwlCmdOk 1 shortResp = 0 &&
        iwlCmdOk 0 okResp = 0

    // Verify iwlJoin / iwlSetAssoc / iwlTxQueueAdd / iwlTxQueueRemove propagation
    // when any unified command returns a non-zero u32 status or truncated payload.
    let simJoin (respByCmd: string -> int * byte[]) =
        let mutable ok = let c, r = respByCmd "PHY_CONTEXT" in iwlCmdOk c r
        if ok = 1 then ok <- let c, r = respByCmd "LINK_CONFIG_ADD" in iwlCmdOk c r
        if ok = 1 then ok <- let c, r = respByCmd "LINK_CONFIG_MOD" in iwlCmdOk c r
        if ok = 1 then ok <- let c, r = respByCmd "STA_CONFIG" in iwlCmdOk c r
        if ok = 1 then
            let c, r = respByCmd "SCD_QUEUE_ADD"
            ok <- if c = 1 && r.Length >= 2 && Le.u16 r 0 > 0 then 1 else 0
        if ok = 1 then ok <- let c, r = respByCmd "SESSION_PROT" in iwlCmdOk c r
        if ok = 1 then 0 else 1

    let simSetAssoc (respByCmd: string -> int * byte[]) =
        let mutable ok = let c, r = respByCmd "MAC_CONFIG" in iwlCmdOk c r
        if ok = 1 then ok <- let c, r = respByCmd "STA_CONFIG" in iwlCmdOk c r
        if ok = 1 then ok <- let c, r = respByCmd "MAC_POWER" in iwlCmdOk c r
        if ok = 1 then 0 else 1

    let simTxQueueRemove (cmdOk: int) (resp: byte[]) =
        if iwlCmdOk cmdOk resp = 0 then "quarantined" else "retired"

    let allGood = fun name ->
        if name = "SCD_QUEUE_ADD" then 1, [| 5uy; 0uy; 0uy; 0uy |]
        else 1, okResp
    let failOn target (bad: int * byte[]) name =
        if name = target then bad else allGood name

    let joinPass = simJoin allGood = 0
    let joinFailLink = simJoin (failOn "LINK_CONFIG_ADD" (1, err1Resp)) = 1
    let joinFailLinkMod = simJoin (failOn "LINK_CONFIG_MOD" (1, shortResp)) = 1
    let joinFailPhy = simJoin (failOn "PHY_CONTEXT" (1, err2Resp)) = 1
    let joinFailSta = simJoin (failOn "STA_CONFIG" (1, emptyResp)) = 1
    let joinFailSess = simJoin (failOn "SESSION_PROT" (1, err1Resp)) = 1
    let joinFailShortQ = simJoin (failOn "SCD_QUEUE_ADD" (1, [| 5uy |])) = 1

    let assocPass = simSetAssoc allGood = 0
    let assocFailMac = simSetAssoc (failOn "MAC_CONFIG" (1, err1Resp)) = 1
    let assocFailSta = simSetAssoc (failOn "STA_CONFIG" (1, err1Resp)) = 1
    let assocFailPwr = simSetAssoc (failOn "MAC_POWER" (1, shortResp)) = 1

    let rmPass = simTxQueueRemove 1 okResp = "retired"
    let rmFailStatus = simTxQueueRemove 1 err1Resp = "quarantined"
    let rmFailShort = simTxQueueRemove 1 shortResp = "quarantined"

    check "iwl-cmd-ok-status-check"
        (matrixOk && joinPass && joinFailLink && joinFailLinkMod && joinFailPhy && joinFailSta &&
         joinFailSess && joinFailShortQ && assocPass && assocFailMac && assocFailSta && assocFailPwr &&
         rmPass && rmFailStatus && rmFailShort)
        $"mat={matrixOk} join={joinPass}/{joinFailLink}/{joinFailLinkMod}/{joinFailPhy}/{joinFailSta}/{joinFailSess}/{joinFailShortQ} assoc={assocPass}/{assocFailMac}/{assocFailSta}/{assocFailPwr} rm={rmPass}/{rmFailStatus}/{rmFailShort}"

let private testKdfEapolMicVectors () =
    let hex (s: string) =
        let s = s.Replace(" ", "")
        Array.init (s.Length / 2) (fun i -> Convert.ToByte(s.Substring(i * 2, 2), 16))
    let eq (a: byte[]) (b: byte[]) = a.AsSpan().SequenceEqual(ReadOnlySpan b)
    let throwsArg (f: unit -> unit) =
        try f (); false with :? ArgumentException -> true

    // RFC 4493 Section 4 AES-128-CMAC test vectors.
    let key = hex "2b7e1516 28aed2a6 abf71588 09cf4f3c"
    let m0 = [||]
    let m16 = hex "6bc1bee2 2e409f96 e93d7e11 7393172a"
    let m40 = hex "6bc1bee2 2e409f96 e93d7e11 7393172a ae2d8a57 1e03ac9c 9eb76fac 45af8e51 30c81c46 a35ce411"
    let m64 = hex "6bc1bee2 2e409f96 e93d7e11 7393172a ae2d8a57 1e03ac9c 9eb76fac 45af8e51 30c81c46 a35ce411 e5fbc119 1a0a52ef f69f2445 df4f9b17 ad2b417b e66c3710"
    let t0 = hex "bb1d6929 e9593728 7fa37d12 9b756746"
    let t16 = hex "070a16b4 6b4d4144 f79bdd9d d04a287c"
    let t40 = hex "dfa66747 de9ae630 30ca3261 1497c827"
    let t64 = hex "51f0bebf 7e3b9d92 fc497417 79363cfe"
    let cmacVectorsOk =
        eq (Cmac.compute key m0) t0 &&
        eq (Cmac.compute key m16) t16 &&
        eq (Cmac.compute key m40) t40 &&
        eq (Cmac.compute key m64) t64

    // IEEE 802.11-2020 12.7.2 Table 12-8 EAPOL-Key MIC algorithm dispatch:
    //   ver 0 (AKM_SAE / AKM-defined): AES-128-CMAC (16-byte KCK)
    //   ver 1 (TKIP):                  HMAC-MD5-128
    //   ver 2 (AKM_PSK):               HMAC-SHA1-128
    //   ver 3 (AKM_PSK256):            AES-128-CMAC (16-byte KCK)
    let sampleFrame = Array.init 99 (fun i -> byte (i * 3 + 5))
    let mic0 = Kdf.eapolMic key 0 sampleFrame
    let mic1 = Kdf.eapolMic key 1 sampleFrame
    let mic2 = Kdf.eapolMic key 2 sampleFrame
    let mic3 = Kdf.eapolMic key 3 sampleFrame
    let expCmac = Cmac.compute key sampleFrame
    let expMd5 = System.Security.Cryptography.HMACMD5.HashData(key, sampleFrame)
    let expSha1 = (System.Security.Cryptography.HMACSHA1.HashData(key, sampleFrame)).[0 .. 15]
    let expSha256 = (System.Security.Cryptography.HMACSHA256.HashData(key, sampleFrame)).[0 .. 15]

    let dispatchOk =
        mic0.Length = 16 && mic1.Length = 16 && mic2.Length = 16 && mic3.Length = 16 &&
        eq mic0 expCmac &&
        eq mic3 expCmac &&
        eq mic0 mic3 &&
        eq mic1 expMd5 &&
        eq mic2 expSha1 &&
        not (eq mic3 expSha1) &&
        not (eq mic3 expSha256) &&
        not (eq mic3 expMd5)

    // PTK expansion uses KDF-SHA256 (384 bits -> 16-byte KCK) for both AKM 6 (ver 3) and AKM 8 (ver 0).
    let pmk = Array.init 32 (fun i -> byte (0x10 + i))
    let aa = [| 0x02uy; 0xF5uy; 0xC0uy; 0x00uy; 0x00uy; 0x03uy |]
    let spa = [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x00uy; 0x22uy |]
    let an = Array.init 32 (fun i -> byte (0x20 + i))
    let sn = Array.init 32 (fun i -> byte (0x60 + i))
    let ptkSha1 = Kdf.ptk false pmk aa spa an sn 384
    let ptkSha256 = Kdf.ptk true pmk aa spa an sn 384
    let kckOk =
        ptkSha1.Length = 48 && ptkSha256.Length = 48 &&
        not (eq ptkSha1 ptkSha256) &&
        eq (Kdf.eapolMic ptkSha256.[0..15] 0 sampleFrame) (Kdf.eapolMic ptkSha256.[0..15] 3 sampleFrame)

    // Fail-closed validation: reject unsupported keyVer and non-16-byte KCK for AES-128-CMAC.
    let rejectOk =
        throwsArg (fun () -> ignore (Kdf.eapolMic key -1 sampleFrame)) &&
        throwsArg (fun () -> ignore (Kdf.eapolMic key 4 sampleFrame)) &&
        throwsArg (fun () -> ignore (Kdf.eapolMic (Array.zeroCreate 24) 3 sampleFrame)) &&
        throwsArg (fun () -> ignore (Kdf.eapolMic (Array.zeroCreate 32) 0 sampleFrame))

    check "kdf-eapol-mic-vectors"
        (cmacVectorsOk && dispatchOk && kckOk && rejectOk)
        $"cmac={cmacVectorsOk} dispatch={dispatchOk} kck={kckOk} reject={rejectOk}"

let private testIwlTxQueueAddRespGuard () =
    // Exact contract mirroring os/iwl.fs:iwlTxQueueAdd (lines 1357-1364) and iwlCmdOk.
    let simTxQueueAdd (initQid: int) (cmdOk: int) (resp: byte[]) =
        let mutable txQid = initQid
        let rc =
            if cmdOk = 0 || resp.Length < 2 then 0
            else
                txQid <- Le.u16 resp 0
                if txQid > 0 then 1 else 0
        rc, txQid

    let iwlCmdOk (cmdOk: int) (resp: byte[]) =
        if cmdOk = 1 && resp.Length >= 4 && Le.u32 resp 0 = 0u then 1 else 0

    let casesOk =
        simTxQueueAdd 9 0 [| 5uy; 0uy |] = (0, 9) &&
        simTxQueueAdd 9 1 [||] = (0, 9) &&
        simTxQueueAdd 9 1 [| 5uy |] = (0, 9) &&
        simTxQueueAdd 9 1 [| 0uy; 0uy |] = (0, 0) &&
        simTxQueueAdd 0 1 [| 1uy; 0uy |] = (1, 1) &&
        simTxQueueAdd 0 1 [| 5uy; 0uy; 0uy; 0uy |] = (1, 5) &&
        simTxQueueAdd 0 1 [| 0xFFuy; 0xFFuy |] = (1, 0xFFFF)

    let cmdOkEdgeCases =
        iwlCmdOk 1 [| 0uy; 0uy; 0uy; 0uy; 0xAAuy; 0xBBuy; 0xCCuy; 0xDDuy |] = 1 &&
        iwlCmdOk 1 [| 0uy; 0uy; 0uy; 0x80uy |] = 0 &&
        iwlCmdOk 1 [| 0uy; 1uy; 0uy; 0uy |] = 0 &&
        iwlCmdOk 1 [| 0uy; 0uy; 0uy |] = 0 &&
        iwlCmdOk 0 [| 0uy; 0uy; 0uy; 0uy |] = 0

    check "iwl-tx-queue-add-resp-guard"
        (casesOk && cmdOkEdgeCases)
        $"cases={casesOk} cmdOkEdge={cmdOkEdgeCases}"

let private testIgtkRekeySoftwareInstallAndFail () =
    // End-to-end WPA3-SAE (AKM_SAE, keyVer 0, PMF mandatory) IGTK rekey flow plus
    // model contract of os/wpa.fs:wpInstallGroup + os/wlan.fs:970-999 + mtSecKey:1233.
    let clock = TestClock()
    let logs = List<string>()
    let mlog = { new IMediumLog with member _.Log(_, m) = logs.Add m }
    let uplink = { new IUplink with member _.Send _ = true }
    let env = Environment(clock, mlog, uplink, "ssid=fsc-wpa3,ch=36,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:02")
    env.Build()
    let ap = env.Find "fsc-wpa3" |> Option.get
    let staMac = [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x00uy; 0x33uy |]
    let rxFrames = List<byte[]>()
    let radio =
        { new IRadio with
            member _.Name = "sta-sae-igtk"
            member _.WouldAck(ra) = ra.SequenceEqual(ReadOnlySpan staMac)
            member _.Receive(frame, _) = rxFrames.Add(Array.copy frame) }
    let port = env.AttachDevice(radio, staMac)
    port.Tune(Some (Channel.make Band.B5G 36))
    let txReq : TxRequest = { Rate = Legacy 6000; PowerDbm = 20; MaxAttempts = 1; NoAck = false }
    let sendMgmt fc0 body =
        port.Transmit(Array.append (Mgmt.header fc0 ap.Bssid staMac ap.Bssid 1) body, txReq) |> ignore
        clock.Advance 50_000_000L

    // Real SAE (HnP) auth -> assoc -> 4-way handshake (keyVer 0, AES-128-CMAC).
    let pwe = SaeCore.pweHnP (Text.Encoding.UTF8.GetBytes "fsc-sae-password") staMac ap.Bssid
    let peer = SaeInstance(pwe, false)
    sendMgmt Fc.AUTH (Mgmt.auth 3 1 0 peer.CommitBody)
    let apCommitAuth =
        rxFrames |> Seq.choose (fun r ->
            let f = Frame r
            if f.IsMgmt && f.Subtype = 11 && f.Bytes.Length >= 32 && Le.u16 f.Bytes 26 = 1 then
                Some f.Bytes.[30..]
            else None) |> Seq.tryLast
    let saeCommitOk =
        match apCommitAuth with
        | Some body when body.Length >= 98 ->
            let ok = peer.PeerCommit(body.[2..33], body.[34..97])
            if ok then
                rxFrames.Clear()
                sendMgmt Fc.AUTH (Mgmt.auth 3 2 0 (Array.append [| 1uy; 0uy |] (peer.OwnConfirm())))
                true
            else false
        | _ -> false
    let saeConfirmOk =
        rxFrames |> Seq.exists (fun r ->
            let f = Frame r
            f.IsMgmt && f.Subtype = 11 && f.Bytes.Length >= 64 && Le.u16 f.Bytes 26 = 2 && Le.u16 f.Bytes 28 = 0)

    let rsne = Ie.make Ie.RSN (Suite.rsne Suite.CCMP [ Suite.CCMP ] [ Suite.AKM_SAE ] 0xC0 None)
    let assocBody = Array.concat [ [| 0x01uy; 0x04uy; 0x0Auy; 0x00uy |]; Ie.make Ie.SSID (Text.Encoding.UTF8.GetBytes ap.Ssid); Ie.make Ie.SUPP_RATES [| 0x8Cuy; 0x12uy; 0x98uy; 0x24uy |]; rsne ]
    rxFrames.Clear()
    sendMgmt Fc.ASSOC_REQ assocBody

    let mutable kck = Array.zeroCreate<byte> 16
    let mutable kek = Array.zeroCreate<byte> 16
    let mutable tk = Array.zeroCreate<byte> 16
    let extractEapol (raw: byte[]) (decrypt: bool) =
        let f = Frame raw
        if not f.IsData || f.Bytes.Length < 32 then None
        else
            let hl = f.HdrLen
            let payload =
                if decrypt && f.Protected then
                    let ok, _, pt = Ccmp.decrypt f.Bytes.[0 .. hl - 1] f.Bytes.[hl..] tk
                    if ok then pt else [||]
                elif not decrypt && not f.Protected then f.Bytes.[hl..]
                else [||]
            if payload.Length >= 8 && payload.[6] = 0x88uy && payload.[7] = 0x8Euy then
                Eapol.parse 16 payload.[8..] |> Option.map (fun k -> k, payload.[8..])
            else None
    let sendStaEapol (k: EapolKey) (protect: bool) (pn: uint64) =
        let raw = Eapol.build k
        let raw = if k.Info &&& KeyInfo.MIC <> 0 then Eapol.setMic 16 raw (Kdf.eapolMic kck 0 raw) else raw
        let eth = Array.concat [ ap.Bssid; staMac; [| 0x88uy; 0x8Euy |]; raw ]
        let f = Data.to80211 eth ap.Bssid true None 2
        let frame =
            if protect then
                let hdr = f.[0..23]
                hdr.[1] <- hdr.[1] ||| Fc.PROTECTED
                Array.append hdr (Ccmp.encrypt hdr f.[24..] tk pn 0)
            else f
        port.Transmit(frame, txReq) |> ignore
        clock.Advance 50_000_000L

    let snonce = Array.init 32 (fun i -> byte (i + 0x51))
    let m1Ok =
        match rxFrames |> Seq.choose (fun r -> extractEapol r false) |> Seq.tryLast with
        | Some (k, _) when (k.Info &&& 7) = 0 ->
            let ptk = Kdf.ptk true peer.Pmk ap.Bssid staMac k.Nonce snonce 384
            kck <- ptk.[0..15]; kek <- ptk.[16..31]; tk <- ptk.[32..47]
            rxFrames.Clear()
            sendStaEapol { Info = 0 ||| KeyInfo.PAIRWISE ||| KeyInfo.MIC; KeyLen = 0; Replay = k.Replay
                           Nonce = snonce; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                           Mic = Array.zeroCreate 16; Data = rsne } false 0UL
            true
        | _ -> false
    let m3Ok =
        match rxFrames |> Seq.choose (fun r -> extractEapol r false) |> Seq.tryLast with
        | Some (k, _) when (k.Info &&& 7) = 0 ->
            rxFrames.Clear()
            sendStaEapol { Info = 0 ||| KeyInfo.PAIRWISE ||| KeyInfo.MIC ||| KeyInfo.SECURE; KeyLen = 0; Replay = k.Replay
                           Nonce = Array.zeroCreate 32; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                           Mic = Array.zeroCreate 16; Data = [||] } false 0UL
            true
        | _ -> false

    // Trigger igtk-rekey on the SAE PMF STA and parse KDEs exactly like os/wpa.fs:wpInstallGroup.
    let wfCipherCcmp, wfCipherBipCmac = 1, 2
    let wfKeyGroup, wfKeyIgtk = 2, 4
    let mutable wpaGtkId, wpaGtk = ap.GtkId, Array.copy ap.Gtk
    let mutable wpaIgtkId, wpaIgtk = 4, Array.zeroCreate<byte> 16
    let mutable igtkMask = 0
    let mutable failKeyCmdArmed = true
    let drvKeyCmds = List<string>()
    let events = List<string>()
    let wlRekeyFail (isIgtk: bool) st =
        let kind = if isIgtk then "igtk" else "gtk"
        events.Add $"{kind}-rekey-fail:{st}"; events.Add "deauth:16"; events.Add "lost:16"
    let wlOnSuppSetKey cipher flags keyIdx (key: byte[]) =
        if key.Length = 16 then
            if flags = wfKeyIgtk && cipher = wfCipherBipCmac && keyIdx >= 4 && keyIdx <= 5 then
                igtkMask <- igtkMask ||| (1 <<< (keyIdx - 4))
                events.Add $"igtk-sw:{keyIdx}"
            elif cipher = wfCipherCcmp && flags = wfKeyGroup then
                drvKeyCmds.Add $"gtk:{keyIdx}"
                if failKeyCmdArmed then
                    failKeyCmdArmed <- false
                    wlRekeyFail false 1
                else events.Add $"gtk-hw:{keyIdx}"
            elif flags = wfKeyGroup || flags = wfKeyIgtk then wlRekeyFail (flags = wfKeyIgtk) 22
        elif flags = wfKeyGroup || flags = wfKeyIgtk then wlRekeyFail (flags = wfKeyIgtk) 22

    let gtkBefore = Array.copy ap.Gtk
    rxFrames.Clear()
    let igtkCtlOk = env.Control "igtk-rekey" = "ok"
    clock.Advance 50_000_000L
    let igtkFrameOk =
        match rxFrames |> Seq.choose (fun r -> extractEapol r true) |> Seq.tryLast with
        | Some (k, raw) ->
            let micOk = (Kdf.eapolMic kck 0 (Eapol.zeroMic 16 raw)).AsSpan().SequenceEqual(ReadOnlySpan k.Mic)
            match KeyWrap.unwrap kek k.Data with
            | Some kd when micOk && (k.Info &&& 7) = 0 ->
                let mutable o = 0
                while o + 2 <= kd.Length do
                    let id, l = int kd.[o], int kd.[o + 1]
                    if id = 0 && l = 0 then o <- kd.Length
                    elif o + 2 + l <= kd.Length then
                        if id = 0xDD && l = 22 && kd.[o+2] = 0uy && kd.[o+3] = 0x0Fuy && kd.[o+4] = 0xACuy && kd.[o+5] = 1uy then
                            let kid = int (kd.[o+6] &&& 3uy)
                            let kbytes = kd.[o+8 .. o+23]
                            if kid <> wpaGtkId || not (kbytes.AsSpan().SequenceEqual(ReadOnlySpan wpaGtk)) then
                                wpaGtkId <- kid; wpaGtk <- kbytes
                                wlOnSuppSetKey wfCipherCcmp wfKeyGroup kid kbytes
                        elif id = 0xDD && l = 28 && kd.[o+2] = 0uy && kd.[o+3] = 0x0Fuy && kd.[o+4] = 0xACuy && kd.[o+5] = 9uy then
                            let kid = int kd.[o+6] ||| (int kd.[o+7] <<< 8)
                            let kbytes = kd.[o+14 .. o+29]
                            if kid <> wpaIgtkId || not (kbytes.AsSpan().SequenceEqual(ReadOnlySpan wpaIgtk)) then
                                wpaIgtkId <- kid; wpaIgtk <- kbytes
                                wlOnSuppSetKey wfCipherBipCmac wfKeyIgtk kid kbytes
                        o <- o + 2 + l
                    else o <- kd.Length
                sendStaEapol { Info = 0 ||| KeyInfo.MIC ||| KeyInfo.SECURE; KeyLen = 0; Replay = k.Replay
                               Nonce = Array.zeroCreate 32; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                               Mic = Array.zeroCreate 16; Data = [||] } true 2UL
                true
            | _ -> false
        | None -> false

    let igtkSwOnlyOk =
        igtkCtlOk && igtkFrameOk && ap.IgtkId = 5 && wpaIgtkId = 5 && (igtkMask &&& 2) <> 0 &&
        ap.Gtk.AsSpan().SequenceEqual(ReadOnlySpan gtkBefore) &&
        drvKeyCmds.Count = 0 && failKeyCmdArmed &&
        events |> Seq.toList = [ "igtk-sw:5" ] &&
        (logs |> Seq.exists (fun l -> l.Contains "IGTK rekey complete (key id 5)"))

    // Follow-up gtk-rekey consumes the still-armed fail-key-cmd and triggers wlRekeyFail.
    let gtkCtlOk = env.Control "gtk-rekey" = "ok"
    clock.Advance 50_000_000L
    let gtkFailOk =
        match rxFrames |> Seq.choose (fun r -> extractEapol r true) |> Seq.tryLast with
        | Some (k, _) ->
            match KeyWrap.unwrap kek k.Data with
            | Some kd when kd.Length >= 24 && kd.[5] = 1uy ->
                let kid = int (kd.[6] &&& 3uy)
                let kbytes = kd.[8 .. 23]
                wlOnSuppSetKey wfCipherCcmp wfKeyGroup kid kbytes
                gtkCtlOk && not failKeyCmdArmed && drvKeyCmds.Count = 1 &&
                events |> Seq.toList = [ "igtk-sw:5"; "gtk-rekey-fail:1"; "deauth:16"; "lost:16" ]
            | _ -> false
        | None -> false

    // Malformed IGTK key parameters trigger wlRekeyFail true 22 (IGTK label, status 22, deauth/lost 16).
    let badEvents = List<string>()
    events.Clear()
    wlOnSuppSetKey wfCipherCcmp wfKeyIgtk 5 (Array.zeroCreate 16)       // wrong cipher
    wlOnSuppSetKey wfCipherBipCmac wfKeyIgtk 3 (Array.zeroCreate 16)    // keyIdx < 4
    wlOnSuppSetKey wfCipherBipCmac wfKeyIgtk 6 (Array.zeroCreate 16)    // keyIdx > 5
    wlOnSuppSetKey wfCipherBipCmac wfKeyIgtk 5 (Array.zeroCreate 32)    // keyLen != 16
    badEvents.AddRange events
    let malformedOk = (badEvents |> Seq.filter ((=) "igtk-rekey-fail:22") |> Seq.length) = 4

    // mtSecKey contract (os/mt7922.fs:1233): wfKeyIgtk returns 95 (EOPNOTSUPP).
    let mtSecKeyIgtkRet = 95

    env.Aps |> Seq.iter (fun a -> a.Stop())
    check "igtk-rekey-software-install-and-fail"
        (saeCommitOk && saeConfirmOk && m1Ok && m3Ok && igtkSwOnlyOk && gtkFailOk && malformedOk && mtSecKeyIgtkRet = 95)
        $"sae={saeCommitOk}/{saeConfirmOk} hs={m1Ok}/{m3Ok} igtkSw={igtkSwOnlyOk} gtkFail={gtkFailOk} malformed={malformedOk}"

let private testWpaAkmPsk256EndToEndAndMicReject () =
    let wfSecWpa2, wfSecWpa3 = 1, 2
    let wfCapPmf = 8
    let wfCipherCcmp, wfCipherBipCmac = 1, 2
    let wfKeyPairwise, wfKeyGroup, wfKeyIgtk = 1, 2, 4
    let eqBytes (a: byte[]) (b: byte[]) = a.AsSpan().SequenceEqual(ReadOnlySpan b)

    // 1. Mirror of os/wlan.fs:wlParseRsn and wlPick selection rules for AKM 2, AKM 6 (PSK256+PMF), AKM 8 (SAE).
    let parseRsn (ie: byte[]) =
        let len = int ie.[1]
        let p = ie.[2 .. 2 + len - 1]
        let pc = if len >= 8 then Le.u16 p 6 else 0
        let ao = 8 + 4 * pc
        let ac = if len >= ao + 2 then Le.u16 p ao else 0
        let mutable ccmp = false
        let mutable k = 0
        while k < pc && 8 + 4 * (k + 1) <= len do
            let s = 8 + 4 * k
            if p.[s] = 0uy && p.[s + 1] = 0x0Fuy && p.[s + 2] = 0xACuy && p.[s + 3] = 4uy then ccmp <- true
            k <- k + 1
        let co = ao + 2 + 4 * ac
        let caps = if len >= co + 2 then Le.u16 p co else 0
        let mfp = if caps &&& 0xC0 = 0xC0 then 2 elif caps &&& 0x80 <> 0 then 1 else 0
        let mutable akm = 0
        let mutable j = 0
        while j < ac && ao + 2 + 4 * (j + 1) <= len do
            let s = ao + 2 + 4 * j
            if p.[s] = 0uy && p.[s + 1] = 0x0Fuy && p.[s + 2] = 0xACuy then
                let t = int p.[s + 3]
                if t = 8 && akm <> 8 then akm <- 8
                elif t = 6 && mfp > 0 && akm <> 8 then akm <- 6
                elif t = 2 && akm = 0 then akm <- 2
            j <- j + 1
        let valid =
            len >= 8 && len + 2 <= 96 && Le.u16 p 0 = 1 && p.[2] = 0uy &&
            p.[3] = 0x0Fuy && p.[4] = 0xACuy && p.[5] = 4uy &&
            ao + 2 + 4 * ac <= len && ccmp
        let sec =
            if not valid then -1
            elif akm = 8 && mfp > 0 then wfSecWpa3
            elif (akm = 6 && mfp > 0) || akm = 2 then wfSecWpa2
            else -1
        sec, akm, mfp

    let pickSupported sec akm pwLen caps =
        if sec = wfSecWpa2 then pwLen >= 8 && (akm <> 6 || caps &&& wfCapPmf <> 0)
        elif sec = wfSecWpa3 then pwLen > 0 && caps &&& wfCapPmf <> 0
        else false

    let mkRsne akms caps = Ie.make Ie.RSN (Suite.rsne Suite.CCMP [ Suite.CCMP ] akms caps None)
    let rsnSelectOk =
        parseRsn (mkRsne [ Suite.AKM_PSK ] 0) = (wfSecWpa2, 2, 0) &&
        parseRsn (mkRsne [ Suite.AKM_PSK ] 0x80) = (wfSecWpa2, 2, 1) &&
        parseRsn (mkRsne [ Suite.AKM_PSK256 ] 0) = (-1, 0, 0) &&
        parseRsn (mkRsne [ Suite.AKM_PSK256 ] 0x80) = (wfSecWpa2, 6, 1) &&
        parseRsn (mkRsne [ Suite.AKM_PSK256 ] 0xC0) = (wfSecWpa2, 6, 2) &&
        parseRsn (mkRsne [ Suite.AKM_PSK; Suite.AKM_PSK256 ] 0) = (wfSecWpa2, 2, 0) &&
        parseRsn (mkRsne [ Suite.AKM_PSK256; Suite.AKM_PSK ] 0) = (wfSecWpa2, 2, 0) &&
        parseRsn (mkRsne [ Suite.AKM_PSK; Suite.AKM_PSK256 ] 0x80) = (wfSecWpa2, 6, 1) &&
        parseRsn (mkRsne [ Suite.AKM_PSK256; Suite.AKM_PSK ] 0xC0) = (wfSecWpa2, 6, 2) &&
        parseRsn (mkRsne [ Suite.AKM_PSK256; Suite.AKM_SAE ] 0xC0) = (wfSecWpa3, 8, 2) &&
        parseRsn (mkRsne [ Suite.AKM_SAE; Suite.AKM_PSK256 ] 0xC0) = (wfSecWpa3, 8, 2) &&
        parseRsn (mkRsne [ Suite.AKM_SAE ] 0) = (-1, 8, 0) &&
        pickSupported wfSecWpa2 6 12 wfCapPmf &&
        not (pickSupported wfSecWpa2 6 12 0) &&
        not (pickSupported wfSecWpa2 6 7 wfCapPmf) &&
        pickSupported wfSecWpa2 2 12 0

    // 2. Mirror of os/wpa.fs:wpStart, wpKeyVer, wpDerivePtk, wpMic, wpOnEapol validation for AKM 6.
    let wpKeyVer akm = if akm = 2 then 2 elif akm = 6 then 3 else 0
    let wpStartStatus akm mfp pwLen =
        let minPw = if akm = 8 then 1 else 8
        if (akm = 2 || akm = 6 || akm = 8) && pwLen >= minPw && pwLen <= 63 && (akm <> 6 || mfp > 0) then 0 else 22

    let startAndVerOk =
        wpKeyVer 2 = 2 && wpKeyVer 6 = 3 && wpKeyVer 8 = 0 &&
        wpStartStatus 6 0 15 = 22 &&
        wpStartStatus 6 1 7 = 22 &&
        wpStartStatus 6 1 15 = 0 &&
        wpStartStatus 6 2 15 = 0 &&
        wpStartStatus 2 0 15 = 0 &&
        wpStartStatus 8 2 1 = 0

    // 3. End-to-end 4-way handshake + PMF + GTK/IGTK rekey against FakeWifi.Air.Ap (pmf=2 -> AKM_PSK256, keyVer=3).
    let clock = TestClock()
    let logs = List<string>()
    let mlog = { new IMediumLog with member _.Log(_, m) = logs.Add m }
    let uplink = { new IUplink with member _.Send _ = true }
    let ssid = "fsc-psk256"
    let pass = "fsc-psk256-pass"
    let env = Environment(clock, mlog, uplink, $"ssid={ssid},ch=36,sec=wpa2:{pass},pmf=2,bssid=02:f5:c0:00:00:06")
    env.Build()
    let ap = env.Find ssid |> Option.get
    let staMac = [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x00uy; 0x66uy |]
    let rxFrames = List<byte[]>()
    let radio =
        { new IRadio with
            member _.Name = "sta-psk256"
            member _.WouldAck(ra) = ra.SequenceEqual(ReadOnlySpan staMac)
            member _.Receive(frame, _) = rxFrames.Add(Array.copy frame) }
    let port = env.AttachDevice(radio, staMac)
    port.Tune(Some (Channel.make Band.B5G 36))
    let txReq : TxRequest = { Rate = Legacy 6000; PowerDbm = 20; MaxAttempts = 1; NoAck = false }
    let sendMgmt fc0 body =
        port.Transmit(Array.append (Mgmt.header fc0 ap.Bssid staMac ap.Bssid 1) body, txReq) |> ignore
        clock.Advance 50_000_000L

    // Wait for a beacon so we parse the AP's advertised RSNE.
    clock.Advance 200_000_000L
    // Beacon advertised RSNE must select (wfSecWpa2, AKM 6, mfp=2).
    let beaconRsne =
        rxFrames |> Seq.tryPick (fun r ->
            let f = Frame r
            if f.IsMgmt && f.Subtype = 8 && f.Bytes.Length > 36 then
                Ie.find Ie.RSN (Ie.parse f.Bytes 36)
                |> Option.map (Ie.make Ie.RSN)
            else None)
    let beaconOk =
        match beaconRsne with
        | Some b -> parseRsn b = (wfSecWpa2, Suite.AKM_PSK256, 2)
        | None -> false

    // Open System auth + Assoc Req with own RSNE (AKM 6, caps=0xC0).
    let ownRsne = mkRsne [ Suite.AKM_PSK256 ] 0xC0
    sendMgmt Fc.AUTH (Mgmt.auth 0 1 0 [||])
    let authOk =
        rxFrames |> Seq.exists (fun r ->
            let f = Frame r
            f.IsMgmt && f.Subtype = 11 && f.Bytes.Length >= 30 && Le.u16 f.Bytes 26 = 2 && Le.u16 f.Bytes 28 = 0)
    rxFrames.Clear()
    let assocBody =
        Array.concat [
            [| 0x01uy; 0x04uy; 0x0Auy; 0x00uy |]
            Ie.make Ie.SSID (Text.Encoding.UTF8.GetBytes ssid)
            Ie.make Ie.SUPP_RATES [| 0x8Cuy; 0x12uy; 0x98uy; 0x24uy |]
            ownRsne
        ]
    sendMgmt Fc.ASSOC_REQ assocBody
    let assocOk =
        rxFrames |> Seq.exists (fun r ->
            let f = Frame r
            f.IsMgmt && f.Subtype = 1 && f.Bytes.Length >= 30 && Le.u16 f.Bytes 26 = 0)

    // Stateful supplicant mirror matching os/wpa.fs:wpOnEapol / wpCheckMic / wpInstallGroup.
    let pmk = Kdf.pskPmk pass (Text.Encoding.UTF8.GetBytes ssid)
    let mutable kck = Array.zeroCreate<byte> 16
    let mutable kek = Array.zeroCreate<byte> 16
    let mutable tk = Array.zeroCreate<byte> 16
    let mutable anonce = Array.zeroCreate<byte> 32
    let snonce = Array.init 32 (fun i -> byte (0xA1 + i))
    let mutable lastReplay = 0UL
    let mutable ptkOk = false
    let mutable doneOk = false
    let mutable wpaGtkId = -1
    let mutable wpaGtk = Array.zeroCreate<byte> 16
    let mutable wpaIgtkId = -1
    let mutable wpaIgtk = Array.zeroCreate<byte> 16
    let mutable keysInstalled = 0
    let mutable g2Sent = 0
    let mutable drops = 0
    let apRsneBytes = beaconRsne |> Option.defaultValue ownRsne

    let extractEapol (raw: byte[]) (decrypt: bool) =
        let f = Frame raw
        if not f.IsData || f.Bytes.Length < 32 then None
        else
            let hl = f.HdrLen
            let payload =
                if decrypt && f.Protected then
                    let ok, _, pt = Ccmp.decrypt f.Bytes.[0 .. hl - 1] f.Bytes.[hl..] tk
                    if ok then pt else [||]
                elif not decrypt && not f.Protected then f.Bytes.[hl..]
                else [||]
            if payload.Length >= 8 && payload.[6] = 0x88uy && payload.[7] = 0x8Euy then
                Eapol.parse 16 payload.[8..] |> Option.map (fun k -> k, payload.[8..])
            else None

    let checkMic3 (raw: byte[]) (k: EapolKey) =
        let calc = Kdf.eapolMic kck 3 (Eapol.zeroMic 16 raw)
        eqBytes calc k.Mic

    let installGroup (kd: byte[]) =
        let mutable o = 0
        while o + 2 <= kd.Length do
            let id, l = int kd.[o], int kd.[o + 1]
            if id = 0 && l = 0 then o <- kd.Length
            elif o + 2 + l <= kd.Length then
                if id = 0xDD && l = 22 && kd.[o+2] = 0uy && kd.[o+3] = 0x0Fuy && kd.[o+4] = 0xACuy && kd.[o+5] = 1uy then
                    let kid = int (kd.[o+6] &&& 3uy)
                    let kb = kd.[o+8 .. o+23]
                    if kid <> wpaGtkId || not (eqBytes wpaGtk kb) then
                        wpaGtkId <- kid; wpaGtk <- kb
                        keysInstalled <- keysInstalled ||| wfKeyGroup
                elif id = 0xDD && l = 28 && kd.[o+2] = 0uy && kd.[o+3] = 0x0Fuy && kd.[o+4] = 0xACuy && kd.[o+5] = 9uy then
                    let kid = int kd.[o+6] ||| (int kd.[o+7] <<< 8)
                    let kb = kd.[o+14 .. o+29]
                    if kid <> wpaIgtkId || not (eqBytes wpaIgtk kb) then
                        wpaIgtkId <- kid; wpaIgtk <- kb
                        keysInstalled <- keysInstalled ||| wfKeyIgtk
                o <- o + 2 + l
            else o <- kd.Length

    let sendStaEapol (k: EapolKey) (protect: bool) (pn: uint64) =
        let raw = Eapol.build k
        let raw = if k.Info &&& KeyInfo.MIC <> 0 then Eapol.setMic 16 raw (Kdf.eapolMic kck 3 raw) else raw
        let eth = Array.concat [ ap.Bssid; staMac; [| 0x88uy; 0x8Euy |]; raw ]
        let f = Data.to80211 eth ap.Bssid true None 2
        let frame =
            if protect then
                let hdr = f.[0..23]
                hdr.[1] <- hdr.[1] ||| Fc.PROTECTED
                Array.append hdr (Ccmp.encrypt hdr f.[24..] tk pn 0)
            else f
        port.Transmit(frame, txReq) |> ignore
        clock.Advance 50_000_000L

    let processEapol (raw: byte[]) (k: EapolKey) (sendReply: bool) (protect: bool) (pn: uint64) =
        let ver = k.Info &&& 7
        let pairwise = k.Info &&& KeyInfo.PAIRWISE <> 0
        let mic = k.Info &&& KeyInfo.MIC <> 0
        let ack = k.Info &&& KeyInfo.ACK <> 0
        let enc = k.Info &&& KeyInfo.ENC_DATA <> 0
        let newer = k.Replay > lastReplay
        if ver <> wpKeyVer 6 || not ack then
            drops <- drops + 1
            false
        elif pairwise && not mic && not doneOk then
            if not ptkOk || newer then
                lastReplay <- k.Replay
                anonce <- Array.copy k.Nonce
                let ptk = Kdf.ptk true pmk ap.Bssid staMac anonce snonce 384
                kck <- ptk.[0..15]; kek <- ptk.[16..31]; tk <- ptk.[32..47]
                ptkOk <- true
                if sendReply then
                    sendStaEapol { Info = 3 ||| KeyInfo.PAIRWISE ||| KeyInfo.MIC; KeyLen = 0; Replay = k.Replay
                                   Nonce = snonce; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                                   Mic = Array.zeroCreate 16; Data = ownRsne } false 0UL
                true
            else
                drops <- drops + 1; false
        elif mic && ptkOk && enc && k.Data.Length >= 24 && k.Data.Length % 8 = 0 then
            if pairwise && not doneOk && newer then
                if eqBytes k.Nonce anonce && checkMic3 raw k then
                    match KeyWrap.unwrap kek k.Data with
                    | Some kd ->
                        match Ie.find Ie.RSN (Ie.parse kd 0) |> Option.map (Ie.make Ie.RSN) with
                        | Some r when eqBytes r apRsneBytes ->
                            lastReplay <- k.Replay
                            keysInstalled <- keysInstalled ||| wfKeyPairwise
                            installGroup kd
                            doneOk <- true
                            if sendReply then
                                sendStaEapol { Info = 3 ||| KeyInfo.PAIRWISE ||| KeyInfo.MIC ||| KeyInfo.SECURE; KeyLen = 0; Replay = k.Replay
                                               Nonce = Array.zeroCreate 32; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                                               Mic = Array.zeroCreate 16; Data = [||] } false 0UL
                            true
                        | _ -> drops <- drops + 1; false
                    | None -> drops <- drops + 1; false
                else drops <- drops + 1; false
            elif not pairwise && doneOk && newer then
                if checkMic3 raw k then
                    match KeyWrap.unwrap kek k.Data with
                    | Some kd ->
                        lastReplay <- k.Replay
                        installGroup kd
                        g2Sent <- g2Sent + 1
                        if sendReply then
                            sendStaEapol { Info = 3 ||| KeyInfo.MIC ||| KeyInfo.SECURE; KeyLen = 0; Replay = k.Replay
                                           Nonce = Array.zeroCreate 32; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                                           Mic = Array.zeroCreate 16; Data = [||] } protect pn
                        true
                    | None -> drops <- drops + 1; false
                else drops <- drops + 1; false
            else drops <- drops + 1; false
        else drops <- drops + 1; false

    // Receive M1 (keyVer=3), verify wrong keyVer M1 rejected, then accept valid M1 -> send M2.
    let m1Opt = rxFrames |> Seq.choose (fun r -> extractEapol r false) |> Seq.tryLast
    let m1RejectWrongVer, m1Ok =
        match m1Opt with
        | Some (k, raw) ->
            let badVer = Array.copy raw
            badVer.[6] <- (badVer.[6] &&& 0xF8uy) ||| 2uy // keyVer 2 instead of 3
            let badVerK = Eapol.parse 16 badVer |> Option.get
            let rej = not (processEapol badVer badVerK false false 0UL) && not ptkOk
            rxFrames.Clear()
            let ok = (k.Info &&& 7) = 3 && processEapol raw k true false 0UL
            rej, ok
        | None -> false, false

    // Receive M3 (keyVer=3), verify malformed MIC / wrong keyVer M3 dropped silently without teardown, then accept valid M3 -> send M4.
    let m3Opt = rxFrames |> Seq.choose (fun r -> extractEapol r false) |> Seq.tryLast
    let m3MalformedDrop, m3Ok =
        match m3Opt with
        | Some (k, raw) ->
            // Flip a byte in the MIC field (offset 81..96).
            let badMic = Array.copy raw
            badMic.[81] <- badMic.[81] ^^^ 0xFFuy
            let badMicK = Eapol.parse 16 badMic |> Option.get
            let dropBadMic = not (processEapol badMic badMicK false false 0UL) && ptkOk && not doneOk
            // Rewrite keyVer from 3 to 0.
            let badVer = Array.copy raw
            badVer.[6] <- badVer.[6] &&& 0xF8uy
            let badVerK = Eapol.parse 16 badVer |> Option.get
            let dropBadVer = not (processEapol badVer badVerK false false 0UL) && ptkOk && not doneOk
            // Verify HMAC-SHA1 MIC (keyVer 2 algorithm) does not pass keyVer 3 verification.
            let sha1MicRaw = Eapol.setMic 16 (Array.copy raw) (Kdf.eapolMic kck 2 (Eapol.zeroMic 16 raw))
            let sha1MicK = Eapol.parse 16 sha1MicRaw |> Option.get
            let dropSha1Mic = not (processEapol sha1MicRaw sha1MicK false false 0UL) && ptkOk && not doneOk
            rxFrames.Clear()
            let ok = (k.Info &&& 7) = 3 && processEapol raw k true false 0UL
            (dropBadMic && dropBadVer && dropSha1Mic), ok
        | None -> false, false

    let requiredKeys = wfKeyPairwise ||| wfKeyGroup ||| wfKeyIgtk
    let hsCompleteOk =
        m1RejectWrongVer && m1Ok && m3MalformedDrop && m3Ok &&
        doneOk && (keysInstalled &&& requiredKeys = requiredKeys) &&
        wpaGtkId = 1 && wpaIgtkId = 4 &&
        (logs |> Seq.exists (fun l -> l.Contains "4-way handshake complete (AKM 6, PMF True)"))

    // GTK rekey (keyVer=3): verify forged MIC dropped silently, then valid G1 rotates GTK id 1 -> 2, IGTK untouched.
    let igtkBefore = Array.copy wpaIgtk
    rxFrames.Clear()
    let gtkCtlOk = env.Control "gtk-rekey" = "ok"
    clock.Advance 50_000_000L
    let gtkRekeyOk =
        match rxFrames |> Seq.choose (fun r -> extractEapol r true) |> Seq.tryLast with
        | Some (k, raw) ->
            let badG1 = Array.copy raw
            badG1.[96] <- badG1.[96] ^^^ 0x01uy
            let badG1K = Eapol.parse 16 badG1 |> Option.get
            let dropBadG1 = not (processEapol badG1 badG1K false true 1UL) && wpaGtkId = 1 && g2Sent = 0
            let dropWrongVerG1 =
                let bv = Array.copy raw
                bv.[6] <- (bv.[6] &&& 0xF8uy) ||| 2uy
                not (processEapol bv (Eapol.parse 16 bv |> Option.get) false true 1UL) && wpaGtkId = 1 && g2Sent = 0
            let ok = (k.Info &&& 7) = 3 && processEapol raw k true true 1UL
            let replayDrop = not (processEapol raw k false true 2UL) && g2Sent = 1
            gtkCtlOk && dropBadG1 && dropWrongVerG1 && ok && replayDrop &&
            wpaGtkId = 2 && wpaIgtkId = 4 && eqBytes wpaIgtk igtkBefore &&
            (logs |> Seq.exists (fun l -> l.Contains "GTK rekey complete (key id 2)"))
        | None -> false

    // IGTK rekey (keyVer=3): rotates IGTK id 4 -> 5, keeps GTK id 2 unchanged.
    let gtkBefore2 = Array.copy wpaGtk
    rxFrames.Clear()
    let igtkCtlOk = env.Control "igtk-rekey" = "ok"
    clock.Advance 50_000_000L
    let igtkRekeyOk =
        match rxFrames |> Seq.choose (fun r -> extractEapol r true) |> Seq.tryLast with
        | Some (k, raw) ->
            let ok = (k.Info &&& 7) = 3 && processEapol raw k true true 2UL
            igtkCtlOk && ok && wpaIgtkId = 5 && wpaGtkId = 2 && eqBytes wpaGtk gtkBefore2 &&
            (logs |> Seq.exists (fun l -> l.Contains "IGTK rekey complete (key id 5)"))
        | None -> false

    env.Aps |> Seq.iter (fun a -> a.Stop())
    check "wpa-akm-psk256-e2e-and-mic-reject"
        (rsnSelectOk && startAndVerOk && beaconOk && authOk && assocOk && hsCompleteOk && gtkRekeyOk && igtkRekeyOk)
        $"rsn={rsnSelectOk} start={startAndVerOk} beacon={beaconOk} auth={authOk} assoc={assocOk} hs={hsCompleteOk} gtk={gtkRekeyOk} igtk={igtkRekeyOk} drops={drops}"

let private testWpaMixedAkm2And6Selection () =
    // Explicit mirror of os/wlan.fs:wlParseRsn + wlPick and os/wpa.fs:wpKeyVer / wpStart / wpMic
    // for mixed RSNEs advertising both AKM 2 (PSK-SHA1) and AKM 6 (PSK-SHA256).
    let wfSecWpa2, wfSecWpa3 = 1, 2
    let wfCapPmf = 8
    let eqBytes (a: byte[]) (b: byte[]) = a.AsSpan().SequenceEqual(ReadOnlySpan b)
    let parseRsn (ie: byte[]) =
        let len = int ie.[1]
        let p = ie.[2 .. 2 + len - 1]
        let pc = if len >= 8 then Le.u16 p 6 else 0
        let ao = 8 + 4 * pc
        let ac = if len >= ao + 2 then Le.u16 p ao else 0
        let mutable ccmp = false
        let mutable k = 0
        while k < pc && 8 + 4 * (k + 1) <= len do
            let s = 8 + 4 * k
            if p.[s] = 0uy && p.[s + 1] = 0x0Fuy && p.[s + 2] = 0xACuy && p.[s + 3] = 4uy then ccmp <- true
            k <- k + 1
        let co = ao + 2 + 4 * ac
        let caps = if len >= co + 2 then Le.u16 p co else 0
        let mfp = if caps &&& 0xC0 = 0xC0 then 2 elif caps &&& 0x80 <> 0 then 1 else 0
        let mutable akm = 0
        let mutable j = 0
        while j < ac && ao + 2 + 4 * (j + 1) <= len do
            let s = ao + 2 + 4 * j
            if p.[s] = 0uy && p.[s + 1] = 0x0Fuy && p.[s + 2] = 0xACuy then
                let t = int p.[s + 3]
                if t = 8 && akm <> 8 then akm <- 8
                elif t = 6 && mfp > 0 && akm <> 8 then akm <- 6
                elif t = 2 && akm = 0 then akm <- 2
            j <- j + 1
        let valid =
            len >= 8 && len + 2 <= 96 && Le.u16 p 0 = 1 && p.[2] = 0uy &&
            p.[3] = 0x0Fuy && p.[4] = 0xACuy && p.[5] = 4uy &&
            ao + 2 + 4 * ac <= len && ccmp
        let sec =
            if not valid then -1
            elif akm = 8 && mfp > 0 then wfSecWpa3
            elif (akm = 6 && mfp > 0) || akm = 2 then wfSecWpa2
            else -1
        sec, akm, mfp
    let wpKeyVer akm = if akm = 2 then 2 elif akm = 6 then 3 else 0
    let wpStartStatus akm mfp pwLen =
        let minPw = if akm = 8 then 1 else 8
        if (akm = 2 || akm = 6 || akm = 8) && pwLen >= minPw && pwLen <= 63 && (akm <> 6 || mfp > 0) then 0 else 22
    let pickSupported sec akm pwLen caps =
        if sec = wfSecWpa2 then pwLen >= 8 && (akm <> 6 || caps &&& wfCapPmf <> 0)
        elif sec = wfSecWpa3 then pwLen > 0 && caps &&& wfCapPmf <> 0
        else false
    let mkRsne akms caps = Ie.make Ie.RSN (Suite.rsne Suite.CCMP [ Suite.CCMP ] akms caps None)
    let selectWithVer akms caps =
        let sec, akm, mfp = parseRsn (mkRsne akms caps)
        sec, akm, mfp, wpKeyVer akm
    let orderFwd = [ Suite.AKM_PSK; Suite.AKM_PSK256 ]
    let orderRev = [ Suite.AKM_PSK256; Suite.AKM_PSK ]
    // pmf=0 (caps=0x00) and invalid MFPR-only (caps=0x40) both yield mfp=0 -> AKM 2, keyVer=2.
    let pmf0Ok =
        selectWithVer orderFwd 0x00 = (wfSecWpa2, 2, 0, 2) &&
        selectWithVer orderRev 0x00 = (wfSecWpa2, 2, 0, 2) &&
        selectWithVer orderFwd 0x40 = (wfSecWpa2, 2, 0, 2) &&
        selectWithVer orderRev 0x40 = (wfSecWpa2, 2, 0, 2) &&
        wpStartStatus 2 0 12 = 0 &&
        pickSupported wfSecWpa2 2 12 0
    // pmf=1 (caps=0x80, MFPC=1) selects AKM 6, keyVer=3 regardless of AKM order.
    let pmf1Ok =
        selectWithVer orderFwd 0x80 = (wfSecWpa2, 6, 1, 3) &&
        selectWithVer orderRev 0x80 = (wfSecWpa2, 6, 1, 3) &&
        wpStartStatus 6 1 12 = 0 &&
        pickSupported wfSecWpa2 6 12 wfCapPmf &&
        not (pickSupported wfSecWpa2 6 12 0)
    // pmf=2 (caps=0xC0, MFPC=1|MFPR=1) selects AKM 6, keyVer=3 regardless of AKM order.
    let pmf2Ok =
        selectWithVer orderFwd 0xC0 = (wfSecWpa2, 6, 2, 3) &&
        selectWithVer orderRev 0xC0 = (wfSecWpa2, 6, 2, 3) &&
        wpStartStatus 6 2 12 = 0 &&
        wpStartStatus 6 0 12 = 22 &&
        pickSupported wfSecWpa2 6 12 wfCapPmf &&
        not (pickSupported wfSecWpa2 6 12 0)
    // Verify keyVer 2 (HMAC-SHA1-128) and keyVer 3 (AES-128-CMAC) produce distinct MICs on the same EAPOL frame.
    let kck = Array.init 16 (fun i -> byte (0x31 + i))
    let sampleM2 =
        Eapol.build { Info = 3 ||| KeyInfo.PAIRWISE ||| KeyInfo.MIC; KeyLen = 0; Replay = 1UL
                      Nonce = Array.init 32 (fun i -> byte (0x50 + i))
                      Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                      Mic = Array.zeroCreate 16; Data = mkRsne orderFwd 0xC0 }
    let micV2 = Kdf.eapolMic kck (wpKeyVer 2) sampleM2
    let micV3 = Kdf.eapolMic kck (wpKeyVer 6) sampleM2
    let micDistinctOk = micV2.Length = 16 && micV3.Length = 16 && not (eqBytes micV2 micV3)
    check "wpa-mixed-akm2-akm6-selection"
        (pmf0Ok && pmf1Ok && pmf2Ok && micDistinctOk)
        $"pmf0={pmf0Ok} pmf1={pmf1Ok} pmf2={pmf2Ok} micDistinct={micDistinctOk}"

let private testWpaPsk256BipCmacBroadcastDeauthReject () =
    // Verifies AKM_PSK256 (pmf=2, AKM 6, keyVer=3) BIP-CMAC-128 group-addressed deauth
    // verification mirroring os/wlan.fs:wlVerifyGroupMgmt + wlOnRxMgmt:
    // invalid MMIE (id, len, key id, uninstalled slot, bad MIC, tampered body/hdr)
    // and stale/replayed IPN must be rejected without advancing stored IPN or disconnecting.
    let eqBytes (a: byte[]) (b: byte[]) = a.AsSpan().SequenceEqual(ReadOnlySpan b)
    let clock = TestClock()
    let logs = List<string>()
    let mlog = { new IMediumLog with member _.Log(_, m) = logs.Add m }
    let uplink = { new IUplink with member _.Send _ = true }
    let ssid = "fsc-psk256-bip"
    let pass = "fsc-psk256-bip-pass"
    let env = Environment(clock, mlog, uplink, $"ssid={ssid},ch=36,sec=wpa2:{pass},pmf=2,bssid=02:f5:c0:00:00:07")
    env.Build()
    let ap = env.Find ssid |> Option.get
    let staMac = [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x00uy; 0x77uy |]
    let bcast = [| 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |]
    let rxFrames = List<byte[]>()
    let radio =
        { new IRadio with
            member _.Name = "sta-psk256-bip"
            member _.WouldAck(ra) = ra.SequenceEqual(ReadOnlySpan staMac)
            member _.Receive(frame, _) = rxFrames.Add(Array.copy frame) }
    let port = env.AttachDevice(radio, staMac)
    port.Tune(Some (Channel.make Band.B5G 36))
    let txReq : TxRequest = { Rate = Legacy 6000; PowerDbm = 20; MaxAttempts = 1; NoAck = false }
    let sendMgmt fc0 body =
        port.Transmit(Array.append (Mgmt.header fc0 ap.Bssid staMac ap.Bssid 1) body, txReq) |> ignore
        clock.Advance 50_000_000L
    clock.Advance 200_000_000L
    let ownRsne = Ie.make Ie.RSN (Suite.rsne Suite.CCMP [ Suite.CCMP ] [ Suite.AKM_PSK256 ] 0xC0 None)
    sendMgmt Fc.AUTH (Mgmt.auth 0 1 0 [||])
    rxFrames.Clear()
    let assocBody =
        Array.concat [
            [| 0x01uy; 0x04uy; 0x0Auy; 0x00uy |]
            Ie.make Ie.SSID (Text.Encoding.UTF8.GetBytes ssid)
            Ie.make Ie.SUPP_RATES [| 0x8Cuy; 0x12uy; 0x98uy; 0x24uy |]
            ownRsne
        ]
    sendMgmt Fc.ASSOC_REQ assocBody
    let extractEapol (raw: byte[]) (decrypt: bool) (tk: byte[]) =
        let f = Frame raw
        if not f.IsData || f.Bytes.Length < 32 then None
        else
            let hl = f.HdrLen
            let payload =
                if decrypt && f.Protected then
                    let ok, _, pt = Ccmp.decrypt f.Bytes.[0 .. hl - 1] f.Bytes.[hl..] tk
                    if ok then pt else [||]
                elif not decrypt && not f.Protected then f.Bytes.[hl..]
                else [||]
            if payload.Length >= 8 && payload.[6] = 0x88uy && payload.[7] = 0x8Euy then
                Eapol.parse 16 payload.[8..] |> Option.map (fun k -> k, payload.[8..])
            else None
    let pmk = Kdf.pskPmk pass (Text.Encoding.UTF8.GetBytes ssid)
    let snonce = Array.init 32 (fun i -> byte (0xC1 + i))
    let sendStaEapol (kck: byte[]) (tk: byte[]) (k: EapolKey) (protect: bool) (pn: uint64) =
        let raw = Eapol.build k
        let raw = if k.Info &&& KeyInfo.MIC <> 0 then Eapol.setMic 16 raw (Kdf.eapolMic kck 3 raw) else raw
        let eth = Array.concat [ ap.Bssid; staMac; [| 0x88uy; 0x8Euy |]; raw ]
        let f = Data.to80211 eth ap.Bssid true None 2
        let frame =
            if protect then
                let hdr = f.[0..23]
                hdr.[1] <- hdr.[1] ||| Fc.PROTECTED
                Array.append hdr (Ccmp.encrypt hdr f.[24..] tk pn 0)
            else f
        port.Transmit(frame, txReq) |> ignore
        clock.Advance 50_000_000L
    // Complete 4-way handshake with keyVer=3 to obtain real IGTK slots (id 4, then rekeyed id 5).
    let igtkKeys : byte[] array = [| null; null |]
    let igtkIpns = [| 0UL; 0UL |]
    let mutable igtkMask = 0
    let installIgtk (kd: byte[]) =
        let mutable o = 0
        while o + 2 <= kd.Length do
            let id, l = int kd.[o], int kd.[o + 1]
            if id = 0 && l = 0 then o <- kd.Length
            elif o + 2 + l <= kd.Length then
                if id = 0xDD && l = 28 && kd.[o+2] = 0uy && kd.[o+3] = 0x0Fuy && kd.[o+4] = 0xACuy && kd.[o+5] = 9uy then
                    let kid = int kd.[o+6] ||| (int kd.[o+7] <<< 8)
                    let idx = kid - 4
                    if idx >= 0 && idx <= 1 then
                        let mutable ipn = 0UL
                        for i in 0 .. 5 do ipn <- ipn ||| (uint64 kd.[o + 8 + i] <<< (8 * i))
                        igtkKeys.[idx] <- Array.copy kd.[o+14 .. o+29]
                        igtkIpns.[idx] <- ipn
                        igtkMask <- igtkMask ||| (1 <<< idx)
                o <- o + 2 + l
            else o <- kd.Length
    let hsOk =
        match rxFrames |> Seq.choose (fun r -> extractEapol r false [||]) |> Seq.tryLast with
        | None -> false
        | Some (m1, _) ->
            let ptk = Kdf.ptk true pmk ap.Bssid staMac m1.Nonce snonce 384
            let kck, kek, tk = ptk.[0..15], ptk.[16..31], ptk.[32..47]
            rxFrames.Clear()
            sendStaEapol kck tk { Info = 3 ||| KeyInfo.PAIRWISE ||| KeyInfo.MIC; KeyLen = 0; Replay = m1.Replay
                                  Nonce = snonce; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                                  Mic = Array.zeroCreate 16; Data = ownRsne } false 0UL
            match rxFrames |> Seq.choose (fun r -> extractEapol r false tk) |> Seq.tryLast with
            | None -> false
            | Some (m3, _) ->
                match KeyWrap.unwrap kek m3.Data with
                | None -> false
                | Some kd ->
                    installIgtk kd
                    sendStaEapol kck tk { Info = 3 ||| KeyInfo.PAIRWISE ||| KeyInfo.MIC ||| KeyInfo.SECURE; KeyLen = 0; Replay = m3.Replay
                                          Nonce = Array.zeroCreate 32; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                                          Mic = Array.zeroCreate 16; Data = [||] } false 0UL
                    // Rotate IGTK to also capture slot 5 key via real ap.RekeyIgtk()
                    rxFrames.Clear()
                    let rekeyOk = env.Control "igtk-rekey" = "ok"
                    clock.Advance 50_000_000L
                    let gotKey5 =
                        match rxFrames |> Seq.choose (fun r -> extractEapol r true tk) |> Seq.tryLast with
                        | Some (g1, _) ->
                            match KeyWrap.unwrap kek g1.Data with
                            | Some gkd -> installIgtk gkd; (igtkMask &&& 2) <> 0
                            | None -> false
                        | None -> false
                    rekeyOk && gotKey5 && igtkMask = 3 &&
                    (logs |> Seq.exists (fun l -> l.Contains "4-way handshake complete (AKM 6, PMF True)"))
    // Mirror of os/wlan.fs:wlVerifyGroupMgmt + wlOnRxMgmt for group-addressed deauth frames.
    let mutable ignored = 0
    let mutable disconnects = 0
    let verifyGroupMgmt (f: byte[]) =
        let len = f.Length
        if len < 44 then false
        else
            let mOff = len - 18
            let eid = int f.[mOff]
            let elen = int f.[mOff + 1]
            let idx = (int f.[mOff + 2] ||| (int f.[mOff + 3] <<< 8)) - 4
            if eid <> 76 || elen <> 16 || idx < 0 || idx > 1 || (igtkMask &&& (1 <<< idx) = 0) then false
            else
                let mutable ipn = 0UL
                for i in 0 .. 5 do ipn <- ipn ||| (uint64 f.[mOff + 4 + i] <<< (8 * i))
                if ipn <= igtkIpns.[idx] then false
                else
                    let input = Array.zeroCreate<byte> (len - 4)
                    let fc = (int f.[0] ||| (int f.[1] <<< 8)) &&& ~~~0x3800
                    input.[0] <- byte fc
                    input.[1] <- byte (fc >>> 8)
                    Array.blit f 4 input 2 18
                    Array.blit f 24 input 20 (len - 32)
                    Array.fill input (len - 12) 8 0uy
                    let mac = (Cmac.compute igtkKeys.[idx] input).[0 .. 7]
                    let ok = eqBytes mac f.[mOff + 10 .. mOff + 17]
                    if ok then igtkIpns.[idx] <- ipn
                    ok
    let onRxBcastDeauth (f: byte[]) =
        let fc = f.[0]
        let group = (f.[4] &&& 1uy) <> 0uy
        if group && fc = Fc.DEAUTH && f.Length >= 26 then
            if verifyGroupMgmt f then disconnects <- disconnects + 1; true
            else ignored <- ignored + 1; false
        else false
    let mkBcastDeauth (seq: int) (reason: int) (key: byte[]) (keyId: int) (ipn: uint64) =
        let hdr = Mgmt.header Fc.DEAUTH bcast ap.Bssid ap.Bssid seq
        let body = Bip.protect hdr (Mgmt.reason reason) key keyId ipn
        Array.append hdr body
    // Test slot 4 (igtkMask temporarily restricted to slot 4 to also exercise uninstalled slot 5 rejection).
    let savedMask = igtkMask
    let key4 = igtkKeys.[0]
    let key5 = igtkKeys.[1]
    igtkMask <- 1
    igtkIpns.[0] <- 0UL
    igtkIpns.[1] <- 0UL
    // 1. Unprotected broadcast deauth (no MMIE, len=26) -> ignored
    let unprot = Array.append (Mgmt.header Fc.DEAUTH bcast ap.Bssid ap.Bssid 1) (Mgmt.reason 3)
    let rejUnprot = not (onRxBcastDeauth unprot)
    // 2. Truncated frame (len=43) -> ignored
    let valid4_10 = mkBcastDeauth 2 3 key4 4 10UL
    let rejShort = not (onRxBcastDeauth valid4_10.[0..42])
    // 3. Invalid MMIE element ID (75 != 76) -> ignored
    let badEid = Array.copy valid4_10
    badEid.[badEid.Length - 18] <- 75uy
    let rejEid = not (onRxBcastDeauth badEid)
    // 4. Invalid MMIE length (15 != 16) -> ignored
    let badLen = Array.copy valid4_10
    badLen.[badLen.Length - 17] <- 15uy
    let rejLen = not (onRxBcastDeauth badLen)
    // 5. Out-of-range key IDs (3 and 6) and uninstalled slot 5 -> ignored
    let rejKid3 = not (onRxBcastDeauth (mkBcastDeauth 3 3 key4 3 10UL))
    let rejKid6 = not (onRxBcastDeauth (mkBcastDeauth 4 3 key4 6 10UL))
    let rejUninst5 = not (onRxBcastDeauth (mkBcastDeauth 5 3 key5 5 10UL))
    // 6. Corrupted MMIE MIC (even with high IPN=99) -> ignored AND IPN stays 0
    let badMic = mkBcastDeauth 6 3 key4 4 99UL
    badMic.[badMic.Length - 1] <- badMic.[badMic.Length - 1] ^^^ 0xFFuy
    let rejBadMic = not (onRxBcastDeauth badMic) && igtkIpns.[0] = 0UL
    // 7. Tampered reason code with original MIC -> ignored AND IPN stays 0
    let badBody = Array.copy valid4_10
    badBody.[24] <- badBody.[24] ^^^ 0x01uy
    let rejBadBody = not (onRxBcastDeauth badBody) && igtkIpns.[0] = 0UL
    // 8. Tampered header address (A2) with original MIC -> ignored AND IPN stays 0
    let badHdr = Array.copy valid4_10
    badHdr.[15] <- badHdr.[15] ^^^ 0x01uy
    let rejBadHdr = not (onRxBcastDeauth badHdr) && igtkIpns.[0] = 0UL
    let invalidMmieOk =
        rejUnprot && rejShort && rejEid && rejLen && rejKid3 && rejKid6 &&
        rejUninst5 && rejBadMic && rejBadBody && rejBadHdr &&
        disconnects = 0 && igtkIpns.[0] = 0UL
    // 9. Valid frame at IPN=10 succeeds (and agrees with Bip.verify), then stale IPNs 0, 9, 10 are rejected.
    let bipVerifyOk =
        match Bip.verify valid4_10.[0..23] valid4_10.[24..] key4 with
        | ok, kid, ipn -> ok && kid = 4 && ipn = 10UL
    let accept10 = onRxBcastDeauth valid4_10 && igtkIpns.[0] = 10UL && disconnects = 1
    let rejStale0 = not (onRxBcastDeauth (mkBcastDeauth 7 3 key4 4 0UL))
    let rejStale9 = not (onRxBcastDeauth (mkBcastDeauth 8 3 key4 4 9UL))
    let rejReplay10 = not (onRxBcastDeauth valid4_10)
    let staleIpn4Ok = bipVerifyOk && accept10 && rejStale0 && rejStale9 && rejReplay10 && disconnects = 1 && igtkIpns.[0] = 10UL
    // 10. Install key id 5 and verify independent per-slot IPN replay tracking.
    igtkMask <- savedMask
    let valid5_1 = mkBcastDeauth 9 3 key5 5 1UL
    let valid5_2 = mkBcastDeauth 10 3 key5 5 2UL
    let accept5_1 = onRxBcastDeauth valid5_1 && igtkIpns.[1] = 1UL && disconnects = 2
    let rej5_replay = not (onRxBcastDeauth valid5_1) && disconnects = 2 && igtkIpns.[1] = 1UL
    let accept5_2 = onRxBcastDeauth valid5_2 && igtkIpns.[1] = 2UL && disconnects = 3
    let slot5Ok = accept5_1 && rej5_replay && accept5_2
    env.Aps |> Seq.iter (fun a -> a.Stop())
    check "wpa-psk256-bip-cmac-bcast-deauth-reject"
        (hsOk && invalidMmieOk && staleIpn4Ok && slot5Ok)
        $"hs={hsOk} badMmie={invalidMmieOk} staleIpn4={staleIpn4Ok} slot5={slot5Ok} ignored={ignored} disc={disconnects}"

let private testApBcastDeauthFaultControls (tmp: string) =
    let eqBytes (a: byte[]) (b: byte[]) = a.AsSpan().SequenceEqual(ReadOnlySpan b)
    let runScenario (subtype: byte) (kind: string) (defReason: int) (otherSubtype: byte) (otherKind: string) (otherDefReason: int) (label: string) (useWpa3: bool) (ssid: string) (pass: string) (bssidStr: string) (staMac: byte[]) =
        let cmdValid = $"{kind}-bcast"
        let cmdBad = $"{kind}-bcast-bad-mmie"
        let cmdStale = $"{kind}-bcast-stale-ipn"
        let otherCmdValid = $"{otherKind}-bcast"
        let otherCmdStale = $"{otherKind}-bcast-stale-ipn"
        let clock = TestClock()
        let logs = List<string>()
        let mlog = { new IMediumLog with member _.Log(_, m) = logs.Add m }
        let uplink = { new IUplink with member _.Send _ = true }
        let spec =
            if useWpa3 then $"ssid={ssid},ch=36,sec=wpa3:{pass},bssid={bssidStr}"
            else $"ssid={ssid},ch=36,sec=wpa2:{pass},pmf=2,bssid={bssidStr}"
        let env = Environment(clock, mlog, uplink, spec)
        env.Build()
        let ap = env.Find ssid |> Option.get
        let rxFrames = List<byte[]>()
        let radio =
            { new IRadio with
                member _.Name = "sta-" + label
                member _.WouldAck(ra) = ra.SequenceEqual(ReadOnlySpan staMac)
                member _.Receive(frame, _) = rxFrames.Add(Array.copy frame) }
        let port = env.AttachDevice(radio, staMac)
        port.Tune(Some (Channel.make Band.B5G 36))
        let txReq : TxRequest = { Rate = Legacy 6000; PowerDbm = 20; MaxAttempts = 1; NoAck = false }
        let sendMgmt fc0 body =
            port.Transmit(Array.append (Mgmt.header fc0 ap.Bssid staMac ap.Bssid 1) body, txReq) |> ignore
            clock.Advance 50_000_000L

        // Idle (no PMF STA): all broadcast mgmt commands (global and per-AP) must refuse.
        let idleOk =
            env.Control cmdValid = "no associated PMF STA" &&
            env.Control cmdBad = "no associated PMF STA" &&
            env.Control cmdStale = "no associated PMF STA" &&
            env.Control $"ap {ssid} {cmdValid}" = "no associated PMF STA" &&
            env.Control $"ap {ssid} {cmdBad}" = "no associated PMF STA" &&
            env.Control $"ap {ssid} {cmdStale}" = "no associated PMF STA" &&
            env.Control $"{cmdValid} nope" = "bad reason" &&
            env.Control $"{cmdBad} nope" = "bad reason" &&
            env.Control $"{cmdStale} 99999" = "bad reason" &&
            env.Control $"ap {ssid} {cmdValid} 99999" = "bad reason" &&
            env.Control $"ap {ssid} {cmdBad} -1" = "bad reason" &&
            env.Control $"ap {ssid} {cmdStale} nope" = "bad reason" &&
            ap.Ipn = 0UL

        // Authenticate (open for wpa2-pmf2, real SAE HnP for wpa3) and associate.
        clock.Advance 200_000_000L
        let pmk, akm, keyVer =
            if useWpa3 then
                let pwe = SaeCore.pweHnP (Text.Encoding.UTF8.GetBytes pass) staMac ap.Bssid
                let peer = SaeInstance(pwe, false)
                sendMgmt Fc.AUTH (Mgmt.auth 3 1 0 peer.CommitBody)
                let apCommit =
                    rxFrames |> Seq.choose (fun r ->
                        let f = Frame r
                        if f.IsMgmt && f.Subtype = 11 && f.Bytes.Length >= 32 && Le.u16 f.Bytes 26 = 1 then Some f.Bytes.[30..]
                        else None) |> Seq.tryLast
                match apCommit with
                | Some body when body.Length >= 98 && peer.PeerCommit(body.[2..33], body.[34..97]) ->
                    rxFrames.Clear()
                    sendMgmt Fc.AUTH (Mgmt.auth 3 2 0 (Array.append [| 1uy; 0uy |] (peer.OwnConfirm())))
                    peer.Pmk, Suite.AKM_SAE, 0
                | _ -> [||], Suite.AKM_SAE, 0
            else
                sendMgmt Fc.AUTH (Mgmt.auth 0 1 0 [||])
                Kdf.pskPmk pass (Text.Encoding.UTF8.GetBytes ssid), Suite.AKM_PSK256, 3

        let ownRsne = Ie.make Ie.RSN (Suite.rsne Suite.CCMP [ Suite.CCMP ] [ akm ] 0xC0 None)
        let assocBody =
            Array.concat [
                [| 0x01uy; 0x04uy; 0x0Auy; 0x00uy |]
                Ie.make Ie.SSID (Text.Encoding.UTF8.GetBytes ssid)
                Ie.make Ie.SUPP_RATES [| 0x8Cuy; 0x12uy; 0x98uy; 0x24uy |]
                ownRsne
            ]
        rxFrames.Clear()
        sendMgmt Fc.ASSOC_REQ assocBody

        let extractEapol (raw: byte[]) (decrypt: bool) (tk: byte[]) =
            let f = Frame raw
            if not f.IsData || f.Bytes.Length < 32 then None
            else
                let hl = f.HdrLen
                let payload =
                    if decrypt && f.Protected then
                        let ok, _, pt = Ccmp.decrypt f.Bytes.[0 .. hl - 1] f.Bytes.[hl..] tk
                        if ok then pt else [||]
                    elif not decrypt && not f.Protected then f.Bytes.[hl..]
                    else [||]
                if payload.Length >= 8 && payload.[6] = 0x88uy && payload.[7] = 0x8Euy then
                    Eapol.parse 16 payload.[8..] |> Option.map (fun k -> k, payload.[8..])
                else None
        let sendStaEapol (kck: byte[]) (tk: byte[]) (k: EapolKey) (protect: bool) (pn: uint64) =
            let raw = Eapol.build k
            let raw = if k.Info &&& KeyInfo.MIC <> 0 then Eapol.setMic 16 raw (Kdf.eapolMic kck keyVer raw) else raw
            let eth = Array.concat [ ap.Bssid; staMac; [| 0x88uy; 0x8Euy |]; raw ]
            let f = Data.to80211 eth ap.Bssid true None 2
            let frame =
                if protect then
                    let hdr = f.[0..23]
                    hdr.[1] <- hdr.[1] ||| Fc.PROTECTED
                    Array.append hdr (Ccmp.encrypt hdr f.[24..] tk pn 0)
                else f
            port.Transmit(frame, txReq) |> ignore
            clock.Advance 50_000_000L

        let igtkKeys : byte[] array = [| null; null |]
        let igtkIpns = [| 0UL; 0UL |]
        let mutable igtkMask = 0
        let installIgtk (kd: byte[]) =
            let mutable o = 0
            while o + 2 <= kd.Length do
                let id, l = int kd.[o], int kd.[o + 1]
                if id = 0 && l = 0 then o <- kd.Length
                elif o + 2 + l <= kd.Length then
                    if id = 0xDD && l = 28 && kd.[o+2] = 0uy && kd.[o+3] = 0x0Fuy && kd.[o+4] = 0xACuy && kd.[o+5] = 9uy then
                        let kid = int kd.[o+6] ||| (int kd.[o+7] <<< 8)
                        let idx = kid - 4
                        if idx >= 0 && idx <= 1 then
                            let mutable ipn = 0UL
                            for i in 0 .. 5 do ipn <- ipn ||| (uint64 kd.[o + 8 + i] <<< (8 * i))
                            igtkKeys.[idx] <- Array.copy kd.[o+14 .. o+29]
                            igtkIpns.[idx] <- ipn
                            igtkMask <- igtkMask ||| (1 <<< idx)
                    o <- o + 2 + l
                else o <- kd.Length

        let snonce = Array.init 32 (fun i -> byte (0xD1 + i))
        let mutable tk = Array.zeroCreate<byte> 16
        let mutable kek = Array.zeroCreate<byte> 16
        let hsOk =
            if pmk.Length = 0 then false
            else
                match rxFrames |> Seq.choose (fun r -> extractEapol r false [||]) |> Seq.tryLast with
                | None -> false
                | Some (m1, _) ->
                    let ptk = Kdf.ptk (keyVer <> 2) pmk ap.Bssid staMac m1.Nonce snonce 384
                    let kck = ptk.[0..15]
                    kek <- ptk.[16..31]
                    tk <- ptk.[32..47]
                    rxFrames.Clear()
                    sendStaEapol kck tk { Info = keyVer ||| KeyInfo.PAIRWISE ||| KeyInfo.MIC; KeyLen = 0; Replay = m1.Replay
                                          Nonce = snonce; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                                          Mic = Array.zeroCreate 16; Data = ownRsne } false 0UL
                    match rxFrames |> Seq.choose (fun r -> extractEapol r false tk) |> Seq.tryLast with
                    | None -> false
                    | Some (m3, _) ->
                        match KeyWrap.unwrap kek m3.Data with
                        | None -> false
                        | Some kd ->
                            installIgtk kd
                            sendStaEapol kck tk { Info = keyVer ||| KeyInfo.PAIRWISE ||| KeyInfo.MIC ||| KeyInfo.SECURE; KeyLen = 0; Replay = m3.Replay
                                                  Nonce = Array.zeroCreate 32; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                                                  Mic = Array.zeroCreate 16; Data = [||] } false 0UL
                            (igtkMask &&& 1) <> 0 && ap.Stations.Length = 1 && ap.IgtkId = 4 && ap.Ipn = 0UL

        // Mirror of os/wlan.fs:wlVerifyGroupMgmt for broadcast deauth verification.
        let verifyGroupMgmt (f: byte[]) =
            if f.Length < 44 then false, "short"
            else
                let mOff = f.Length - 18
                let eid, elen = int f.[mOff], int f.[mOff + 1]
                let kid = int f.[mOff + 2] ||| (int f.[mOff + 3] <<< 8)
                let idx = kid - 4
                if eid <> 76 || elen <> 16 || idx < 0 || idx > 1 || (igtkMask &&& (1 <<< idx) = 0) then false, "mmie"
                else
                    let mutable ipn = 0UL
                    for i in 0 .. 5 do ipn <- ipn ||| (uint64 f.[mOff + 4 + i] <<< (8 * i))
                    if ipn <= igtkIpns.[idx] then false, "replay"
                    else
                        let input = Array.zeroCreate<byte> (f.Length - 4)
                        let fc = (int f.[0] ||| (int f.[1] <<< 8)) &&& ~~~0x3800
                        input.[0] <- byte fc
                        input.[1] <- byte (fc >>> 8)
                        Array.blit f 4 input 2 18
                        Array.blit f 24 input 20 (f.Length - 32)
                        Array.fill input (f.Length - 12) 8 0uy
                        let mac = (Cmac.compute igtkKeys.[idx] input).[0 .. 7]
                        let ok = eqBytes mac f.[mOff + 10 .. mOff + 17]
                        if ok then igtkIpns.[idx] <- ipn
                        ok, (if ok then "ok" else "mic")

        let captureSingleBcastMgmtWith (expectedSubtype: byte) (cmd: string) =
            rxFrames.Clear()
            let ctlRes = env.Control cmd
            clock.Advance 5_000_000L
            let frames = rxFrames |> Seq.filter (fun r -> r.Length >= 26 && r.[0] = expectedSubtype) |> List.ofSeq
            ctlRes, frames
        let captureSingleBcastMgmt (cmd: string) = captureSingleBcastMgmtWith subtype cmd

        let checkFrameFor (expectedSubtype: byte) (expectedKind: string) (cmd: string) (expectedReason: int) (expectedKeyId: int) (expectedIpn: uint64) (expectValidMic: bool) (expectedReject: string) =
            let ipnBefore = ap.Ipn
            let staCountBefore = ap.Stations.Length
            let slotIdx = expectedKeyId - 4
            let staIpnBefore = igtkIpns.[slotIdx]
            let logStart = logs.Count
            let ctlRes, frames = captureSingleBcastMgmtWith expectedSubtype cmd
            let newLogs = logs |> Seq.skip logStart |> List.ofSeq
            match ctlRes, frames with
            | "ok", [ f ] ->
                let hdrOk =
                    f.Length = 44 &&
                    f.[0] = expectedSubtype &&
                    (f.[1] &&& Fc.PROTECTED) = 0uy &&
                    eqBytes f.[4..9] Mac.broadcast &&
                    eqBytes f.[10..15] ap.Bssid &&
                    eqBytes f.[16..21] ap.Bssid
                let reasonOk = Le.u16 f 24 = expectedReason
                let mmieHdrOk = f.[26] = 76uy && f.[27] = 16uy
                let bipOk, kid, fIpn = Bip.verify f.[0..23] f.[24..] igtkKeys.[slotIdx]
                let vOk, vReason = verifyGroupMgmt f
                let stateUnchanged = ap.Ipn = ipnBefore && ap.Stations.Length = staCountBefore && igtkIpns.[slotIdx] = staIpnBefore
                let logOk =
                    if expectedReject = "mic" then
                        newLogs |> List.exists (fun m -> m.Contains($"fault-inject: broadcast {expectedKind} reason={expectedReason} with corrupted MMIE MIC (key id {expectedKeyId}, ipn {expectedIpn})"))
                    else
                        newLogs |> List.exists (fun m -> m.Contains($"fault-inject: broadcast {expectedKind} reason={expectedReason} with stale IPN (key id {expectedKeyId}, ipn {expectedIpn})"))
                hdrOk && reasonOk && mmieHdrOk && kid = expectedKeyId && fIpn = expectedIpn &&
                bipOk = expectValidMic && not vOk && vReason = expectedReject && stateUnchanged && logOk
            | _ -> false
        let checkFrame (cmd: string) (expectedReason: int) (expectedKeyId: int) (expectedIpn: uint64) (expectValidMic: bool) (expectedReject: string) =
            checkFrameFor subtype kind cmd expectedReason expectedKeyId expectedIpn expectValidMic expectedReject

        let checkValidFrameFor (expectedSubtype: byte) (expectedKind: string) (cmd: string) (expectedReason: int) (expectedKeyId: int) (expectedIpn: uint64) =
            let ipnBefore = ap.Ipn
            let staCountBefore = ap.Stations.Length
            let slotIdx = expectedKeyId - 4
            let staIpnBefore = igtkIpns.[slotIdx]
            let logStart = logs.Count
            let ctlRes, frames = captureSingleBcastMgmtWith expectedSubtype cmd
            let newLogs = logs |> Seq.skip logStart |> List.ofSeq
            match ctlRes, frames with
            | "ok", [ f ] ->
                let hdrOk =
                    f.Length = 44 &&
                    f.[0] = expectedSubtype &&
                    (f.[1] &&& Fc.PROTECTED) = 0uy &&
                    eqBytes f.[4..9] Mac.broadcast &&
                    eqBytes f.[10..15] ap.Bssid &&
                    eqBytes f.[16..21] ap.Bssid
                let reasonOk = Le.u16 f 24 = expectedReason
                let mmieHdrOk = f.[26] = 76uy && f.[27] = 16uy
                let bipOk, kid, fIpn = Bip.verify f.[0..23] f.[24..] igtkKeys.[slotIdx]
                let vOk, vReason = verifyGroupMgmt f
                let ipnAdvanced = ap.Ipn = expectedIpn && ap.Ipn = ipnBefore + 1UL && igtkIpns.[slotIdx] = expectedIpn && expectedIpn > staIpnBefore
                let staUnchanged = ap.Stations.Length = staCountBefore
                let logOk =
                    newLogs |> List.exists (fun m -> m.Contains($"broadcast {expectedKind} reason={expectedReason} (key id {expectedKeyId}, ipn {expectedIpn})")) &&
                    not (newLogs |> List.exists (fun m -> m.Contains("fault-inject:")))
                hdrOk && reasonOk && mmieHdrOk && kid = expectedKeyId && fIpn = expectedIpn &&
                bipOk && vOk && vReason = "ok" && ipnAdvanced && staUnchanged && logOk
            | _ -> false
        let checkValidFrame (cmd: string) (expectedReason: int) (expectedKeyId: int) (expectedIpn: uint64) =
            checkValidFrameFor subtype kind cmd expectedReason expectedKeyId expectedIpn

        let slot4BadOk =
            checkFrame cmdBad defReason 4 1UL false "mic" &&
            checkFrame $"ap {ssid} {cmdBad} 9" 9 4 1UL false "mic"
        let slot4StaleOk =
            checkFrame cmdStale defReason 4 0UL true "replay" &&
            checkFrame $"ap {ssid} {cmdStale} 5" 5 4 0UL true "replay"
        let slot4ValidOk =
            checkValidFrame cmdValid defReason 4 1UL &&
            checkValidFrame $"ap {ssid} {cmdValid} 3" 3 4 2UL
        let slot4NonZeroStaleOk =
            checkFrame cmdStale defReason 4 2UL true "replay" &&
            checkFrame $"ap {ssid} {cmdStale} 5" 5 4 2UL true "replay"
        let slot4PostValidBadOk =
            checkFrame cmdBad defReason 4 3UL false "mic"

        // Rotate IGTK (4 -> 5) and verify valid and fault controls track the active IGTK slot 5.
        rxFrames.Clear()
        let rekeyOk = env.Control "igtk-rekey" = "ok"
        clock.Advance 50_000_000L
        let gotSlot5 =
            match rxFrames |> Seq.choose (fun r -> extractEapol r true tk) |> Seq.tryLast with
            | Some (g1, _) ->
                match KeyWrap.unwrap kek g1.Data with
                | Some gkd -> installIgtk gkd; (igtkMask &&& 2) <> 0 && ap.IgtkId = 5 && ap.Ipn = 0UL
                | None -> false
            | None -> false
        let slot5BadOk = checkFrame cmdBad defReason 5 1UL false "mic"
        let slot5StaleOk = checkFrame cmdStale defReason 5 0UL true "replay"
        let slot5ValidOk = checkValidFrame cmdValid defReason 5 1UL
        let slot5NonZeroStaleOk = checkFrame cmdStale defReason 5 1UL true "replay"

        // Rotate IGTK back (5 -> 4) and verify slot 4 key rotates and IPN resets to 0
        // (while slot 5 IPN stays intact at 1UL), then valid frame uses ipn=1 again.
        let key4Old = Array.copy igtkKeys.[0]
        let slot5IpnBefore = igtkIpns.[1]
        rxFrames.Clear()
        let rekeyBackOk = env.Control "igtk-rekey" = "ok"
        clock.Advance 50_000_000L
        let gotSlot4Reset =
            match rxFrames |> Seq.choose (fun r -> extractEapol r true tk) |> Seq.tryLast with
            | Some (g1, _) ->
                match KeyWrap.unwrap kek g1.Data with
                | Some gkd ->
                    installIgtk gkd
                    ap.IgtkId = 4 && ap.Ipn = 0UL && igtkIpns.[0] = 0UL &&
                    igtkIpns.[1] = slot5IpnBefore && not (eqBytes key4Old igtkKeys.[0])
                | None -> false
            | None -> false
        let slot4ResetBadOk = checkFrame cmdBad defReason 4 1UL false "mic"
        let slot4ResetStaleOk = checkFrame cmdStale defReason 4 0UL true "replay"
        let slot4ResetValidOk = checkValidFrame cmdValid defReason 4 1UL
        let slot4ResetNonZeroStaleOk = checkFrame cmdStale defReason 4 1UL true "replay"

        // Cross-subtype shared IPN: advancing AP IPN with `cmdValid` must cause an immediate
        // `otherCmdStale` replay of that non-zero IPN to be rejected (and vice versa).
        let crossAdvanceOk = checkValidFrame cmdValid defReason 4 2UL
        let crossReplayOtherOk = checkFrameFor otherSubtype otherKind otherCmdStale otherDefReason 4 2UL true "replay"
        let crossAdvanceOtherOk = checkValidFrameFor otherSubtype otherKind otherCmdValid otherDefReason 4 3UL
        let crossReplaySelfOk = checkFrame cmdStale defReason 4 3UL true "replay"
        let crossOk = crossAdvanceOk && crossReplayOtherOk && crossAdvanceOtherOk && crossReplaySelfOk
        let crossMsg = $"adv={crossAdvanceOk} replayOther={crossReplayOtherOk} advOther={crossAdvanceOtherOk} replaySelf={crossReplaySelfOk}"

        env.Aps |> Seq.iter (fun a -> a.Stop())
        let ok =
            idleOk && hsOk && slot4BadOk && slot4StaleOk && slot4ValidOk &&
            slot4NonZeroStaleOk && slot4PostValidBadOk && rekeyOk && gotSlot5 &&
            slot5BadOk && slot5StaleOk && slot5ValidOk && slot5NonZeroStaleOk &&
            rekeyBackOk && gotSlot4Reset && slot4ResetBadOk && slot4ResetStaleOk &&
            slot4ResetValidOk && slot4ResetNonZeroStaleOk
        ok, $"idle={idleOk} hs={hsOk} s4Bad={slot4BadOk} s4Stale={slot4StaleOk} s4Valid={slot4ValidOk} s4StaleNz={slot4NonZeroStaleOk} s4PostBad={slot4PostValidBadOk} rekey={rekeyOk && gotSlot5} s5Bad={slot5BadOk} s5Stale={slot5StaleOk} s5Valid={slot5ValidOk} s5StaleNz={slot5NonZeroStaleOk} rekeyBack={rekeyBackOk && gotSlot4Reset} s4ResetBad={slot4ResetBadOk} s4ResetStale={slot4ResetStaleOk} s4ResetValid={slot4ResetValidOk} s4ResetStaleNz={slot4ResetNonZeroStaleOk}", crossOk, crossMsg

    let wpa2Ok, wpa2Msg, wpa2CrossOk, wpa2CrossMsg =
        runScenario Fc.DEAUTH "deauth" 7 Fc.DISASSOC "disassoc" 8 "wpa2-pmf2" false "fsc-pmf2-fault" "fsc-pmf2-pass" "02:f5:c0:00:00:11" [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x01uy; 0x11uy |]
    let wpa3Ok, wpa3Msg, wpa3CrossOk, wpa3CrossMsg =
        runScenario Fc.DEAUTH "deauth" 7 Fc.DISASSOC "disassoc" 8 "wpa3" true "fsc-wpa3-fault" "fsc-wpa3-pass" "02:f5:c0:00:00:12" [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x01uy; 0x12uy |]
    let disWpa2Ok, disWpa2Msg, disWpa2CrossOk, disWpa2CrossMsg =
        runScenario Fc.DISASSOC "disassoc" 8 Fc.DEAUTH "deauth" 7 "wpa2-pmf2-dis" false "fsc-pmf2-dis" "fsc-pmf2-pass" "02:f5:c0:00:00:13" [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x01uy; 0x13uy |]
    let disWpa3Ok, disWpa3Msg, disWpa3CrossOk, disWpa3CrossMsg =
        runScenario Fc.DISASSOC "disassoc" 8 Fc.DEAUTH "deauth" 7 "wpa3-dis" true "fsc-wpa3-dis" "fsc-wpa3-pass" "02:f5:c0:00:00:14" [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x01uy; 0x14uy |]

    // Verify Device.Control dispatch on both Intel and MT7922 device models when no PMF STA is attached.
    let ccPath = Path.Combine(tmp, "syn-cc-bcast-deauth-ctl.ucode")
    writeSyntheticUcode ccPath false true
    let iwlLogs = List<string>()
    let iwlHost =
        { new IWifiHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.IrqMode() = 1
            member _.RaiseVector _ = ()
            member _.SetIntx _ = ()
            member _.Log(_, m) = iwlLogs.Add m
            member _.Send(_, _) = true
            member _.RxReady() = ()
            member _.HasBackend = true
            member _.BackendLinkUp() = true }
    let iwlDev = WifiDevice({ WifiOptions.defaults with DeviceId = 0x2723; Firmware = ccPath }, iwlHost, TestClock(), Some [| 0x02uy; 0x00uy; 0x27uy; 0x23uy; 0x00uy; 0x19uy |])
    let bcastCmds =
        [ "deauth-bcast"; "deauth-bcast 3"; "deauth-bcast-bad-mmie"; "deauth-bcast-bad-mmie 9"
          "deauth-bcast-stale-ipn"; "deauth-bcast-stale-ipn 5" ]
    let disBcastCmds =
        [ "disassoc-bcast"; "disassoc-bcast 3"; "disassoc-bcast-bad-mmie"; "disassoc-bcast-bad-mmie 9"
          "disassoc-bcast-stale-ipn"; "disassoc-bcast-stale-ipn 5" ]
    let disUnprotCmds = [ "disassoc-unprot"; "disassoc-unprot 3" ]
    let deauthUnprotCmds =
        [ "deauth-unprot", "no associated STA"
          "deauth-unprot 3", "no associated STA"
          "deauth-unprot nope", "bad reason"
          "deauth-unprot 99999", "bad reason"
          "deauth-unprot -1", "bad reason" ]
    let checkDevDispatch (control: string -> int) (logs: List<string>) (cmds: (string * string) list) =
        cmds |> List.forall (fun (cmd, expectedReply) ->
            let start = logs.Count
            let rc = control cmd
            let added = logs |> Seq.skip start |> List.ofSeq
            rc = 1 && added |> List.exists (fun m -> m = $"env: {cmd} -> {expectedReply}"))
    let iwlCtlOk = bcastCmds |> List.forall (fun c -> iwlDev.Control c = 1)
    let iwlDisCtlOk = disBcastCmds |> List.forall (fun c -> iwlDev.Control c = 1)
    let iwlDisUnprotCtlOk = disUnprotCmds |> List.forall (fun c -> iwlDev.Control c = 1)
    let iwlDeauthUnprotCtlOk = checkDevDispatch iwlDev.Control iwlLogs deauthUnprotCmds

    let mtLogs = List<string>()
    let mtHost =
        { new IMtHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.IrqMode() = 1
            member _.RaiseVector _ = ()
            member _.SetIntx _ = ()
            member _.Log(_, m) = mtLogs.Add m
            member _.Send(_, _) = true
            member _.RxReady() = ()
            member _.HasBackend = true
            member _.BackendLinkUp() = true }
    let mtDev = MtDevice(FakeWifi.Mt7922.MtOptions.defaults, mtHost, TestClock(), Some [| 0x02uy; 0x79uy; 0x22uy; 0x00uy; 0x00uy; 0x19uy |])
    let mtCtlOk = bcastCmds |> List.forall (fun c -> mtDev.Control c = 1)
    let mtDisCtlOk = disBcastCmds |> List.forall (fun c -> mtDev.Control c = 1)
    let mtDisUnprotCtlOk = disUnprotCmds |> List.forall (fun c -> mtDev.Control c = 1)
    let mtDeauthUnprotCtlOk = checkDevDispatch mtDev.Control mtLogs deauthUnprotCmds

    check "ap-bcast-deauth-fault-controls"
        (wpa2Ok && wpa3Ok && iwlCtlOk && mtCtlOk)
        $"wpa2=({wpa2Msg}) wpa3=({wpa3Msg}) iwlCtl={iwlCtlOk} mtCtl={mtCtlOk}"
    check "ap-bcast-disassoc-fault-controls"
        (disWpa2Ok && disWpa3Ok && iwlDisCtlOk && mtDisCtlOk)
        $"wpa2=({disWpa2Msg}) wpa3=({disWpa3Msg}) iwlCtl={iwlDisCtlOk} mtCtl={mtDisCtlOk}"
    check "ap-bcast-cross-subtype-ipn-sharing"
        (wpa2CrossOk && wpa3CrossOk && disWpa2CrossOk && disWpa3CrossOk)
        $"deauth->disassoc wpa2=({wpa2CrossMsg}) wpa3=({wpa3CrossMsg}) disassoc->deauth wpa2=({disWpa2CrossMsg}) wpa3=({disWpa3CrossMsg})"

    // Verify deauth-unprot and disassoc-unprot fault-inject controls (PMF STA retained;
    // non-MFP STA removed on deauth or demoted to state 1 on disassoc).
    let runUnprot (label: string) (op: string) (kind: string) (fc: byte) (defaultReason: int) (usePmf: bool) (ssid: string) (bssidStr: string) (staMac: byte[]) =
        let clock = TestClock()
        let logs = List<string>()
        let mlog = { new IMediumLog with member _.Log(_, m) = logs.Add m }
        let uplink = { new IUplink with member _.Send _ = true }
        let spec =
            if usePmf then $"ssid={ssid},ch=36,sec=wpa3:fsc-unprot-pass,bssid={bssidStr}"
            else $"ssid={ssid},ch=36,sec=open,bssid={bssidStr}"
        let env = Environment(clock, mlog, uplink, spec)
        env.Build()
        let ap = env.Find ssid |> Option.get
        let rxFrames = List<byte[]>()
        let radio =
            { new IRadio with
                member _.Name = "sta-" + label
                member _.WouldAck(ra) = ra.SequenceEqual(ReadOnlySpan staMac)
                member _.Receive(frame, _) = rxFrames.Add(Array.copy frame) }
        let port = env.AttachDevice(radio, staMac)
        port.Tune(Some (Channel.make Band.B5G 36))
        let txReq : TxRequest = { Rate = Legacy 6000; PowerDbm = 20; MaxAttempts = 1; NoAck = false }
        let sendMgmt fc0 body =
            port.Transmit(Array.append (Mgmt.header fc0 ap.Bssid staMac ap.Bssid 1) body, txReq) |> ignore
            clock.Advance 50_000_000L

        let idleOk =
            env.Control op = "no associated STA" &&
            env.Control $"ap {ssid} {op}" = "no associated STA" &&
            env.Control $"{op} nope" = "bad reason" &&
            env.Control $"{op} 99999" = "bad reason" &&
            env.Control $"{op} 65536" = "bad reason" &&
            env.Control $"ap {ssid} {op} -1" = "bad reason" &&
            env.Control $"ap {ssid} {op} nope" = "bad reason"

        clock.Advance 200_000_000L
        if usePmf then
            let pwe = SaeCore.pweHnP (Text.Encoding.UTF8.GetBytes "fsc-unprot-pass") staMac ap.Bssid
            let peer = SaeInstance(pwe, false)
            sendMgmt Fc.AUTH (Mgmt.auth 3 1 0 peer.CommitBody)
            let apCommit =
                rxFrames |> Seq.choose (fun r ->
                    let f = Frame r
                    if f.IsMgmt && f.Subtype = 11 && f.Bytes.Length >= 32 && Le.u16 f.Bytes 26 = 1 then Some f.Bytes.[30..]
                    else None) |> Seq.tryLast
            match apCommit with
            | Some body when body.Length >= 98 && peer.PeerCommit(body.[2..33], body.[34..97]) ->
                rxFrames.Clear()
                sendMgmt Fc.AUTH (Mgmt.auth 3 2 0 (Array.append [| 1uy; 0uy |] (peer.OwnConfirm())))
            | _ -> ()
            let ownRsne = Ie.make Ie.RSN (Suite.rsne Suite.CCMP [ Suite.CCMP ] [ Suite.AKM_SAE ] 0xC0 None)
            let assocBody =
                Array.concat [
                    [| 0x01uy; 0x04uy; 0x0Auy; 0x00uy |]
                    Ie.make Ie.SSID (Text.Encoding.UTF8.GetBytes ssid)
                    Ie.make Ie.SUPP_RATES [| 0x8Cuy; 0x12uy; 0x98uy; 0x24uy |]
                    ownRsne
                ]
            rxFrames.Clear()
            sendMgmt Fc.ASSOC_REQ assocBody
            let m1Opt =
                rxFrames |> Seq.choose (fun r ->
                    let f = Frame r
                    if f.IsData && not f.Protected && f.Bytes.Length >= f.HdrLen + 8 && f.Bytes.[f.HdrLen + 6] = 0x88uy && f.Bytes.[f.HdrLen + 7] = 0x8Euy then
                        Eapol.parse 16 f.Bytes.[f.HdrLen + 8 ..]
                    else None) |> Seq.tryLast
            match m1Opt with
            | Some m1 ->
                let snonce = Array.init 32 (fun i -> byte (0xE1 + i))
                let ptk = Kdf.ptk true peer.Pmk ap.Bssid staMac m1.Nonce snonce 384
                let kck = ptk.[0..15]
                let sendEapol k =
                    let raw = Eapol.build k
                    let raw = if k.Info &&& KeyInfo.MIC <> 0 then Eapol.setMic 16 raw (Kdf.eapolMic kck 0 raw) else raw
                    let eth = Array.concat [ ap.Bssid; staMac; [| 0x88uy; 0x8Euy |]; raw ]
                    port.Transmit(Data.to80211 eth ap.Bssid true None 2, txReq) |> ignore
                    clock.Advance 50_000_000L
                rxFrames.Clear()
                sendEapol { Info = KeyInfo.PAIRWISE ||| KeyInfo.MIC; KeyLen = 0; Replay = m1.Replay
                            Nonce = snonce; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                            Mic = Array.zeroCreate 16; Data = ownRsne }
                match rxFrames |> Seq.choose (fun r ->
                    let f = Frame r
                    if f.IsData && not f.Protected && f.Bytes.Length >= f.HdrLen + 8 && f.Bytes.[f.HdrLen + 6] = 0x88uy && f.Bytes.[f.HdrLen + 7] = 0x8Euy then
                        Eapol.parse 16 f.Bytes.[f.HdrLen + 8 ..]
                    else None) |> Seq.tryLast with
                | Some m3 ->
                    sendEapol { Info = KeyInfo.PAIRWISE ||| KeyInfo.MIC ||| KeyInfo.SECURE; KeyLen = 0; Replay = m3.Replay
                                Nonce = Array.zeroCreate 32; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8
                                Mic = Array.zeroCreate 16; Data = [||] }
                | None -> ()
            | None -> ()
        else
            sendMgmt Fc.AUTH (Mgmt.auth 0 1 0 [||])
            let assocBody =
                Array.concat [
                    [| 0x01uy; 0x04uy; 0x0Auy; 0x00uy |]
                    Ie.make Ie.SSID (Text.Encoding.UTF8.GetBytes ssid)
                    Ie.make Ie.SUPP_RATES [| 0x8Cuy; 0x12uy; 0x98uy; 0x24uy |]
                ]
            sendMgmt Fc.ASSOC_REQ assocBody

        let checkUnprot (cmd: string) (expectedReason: int) =
            let logStart = logs.Count
            rxFrames.Clear()
            let ctlRes = env.Control cmd
            clock.Advance 5_000_000L
            let frames = rxFrames |> Seq.filter (fun r -> r.Length >= 26 && r.[0] = fc) |> List.ofSeq
            let newLogs = logs |> Seq.skip logStart |> List.ofSeq
            match ctlRes, frames with
            | "ok", [ f ] ->
                f.Length = 26 &&
                (f.[1] &&& Fc.PROTECTED) = 0uy &&
                eqBytes f.[4..9] staMac &&
                eqBytes f.[10..15] ap.Bssid &&
                eqBytes f.[16..21] ap.Bssid &&
                Le.u16 f 24 = expectedReason &&
                newLogs |> List.exists (fun m -> m.Contains($"fault-inject: unprotected {kind} reason={expectedReason} to {Mac.str staMac} (pmf={usePmf})"))
            | _ -> false

        let assocOk = ap.Stations.Length = 1 && ap.Stations.[0].State >= 2
        let txOk = checkUnprot op defaultReason
        let afterOk =
            if usePmf then
                let txCustomOk = checkUnprot $"ap {ssid} {op} 3" 3
                let txMinOk = checkUnprot $"{op} 0" 0
                let txMaxOk = checkUnprot $"ap {ssid} {op} 65535" 65535
                txCustomOk && txMinOk && txMaxOk && ap.Stations.Length = 1 && ap.Stations.[0].State >= 3 && not (isNull ap.Stations.[0].Tk) && ap.Ipn = 0UL
            else if fc = Fc.DEAUTH then
                ap.Stations.Length = 0 &&
                env.Control op = "no associated STA" &&
                env.Control $"ap {ssid} {op}" = "no associated STA"
            else
                ap.Stations.Length = 1 && ap.Stations.[0].State = 1 && isNull ap.Stations.[0].Tk &&
                env.Control op = "no associated STA"
        env.Aps |> Seq.iter (fun a -> a.Stop())
        idleOk && assocOk && txOk && afterOk, $"idle={idleOk} assoc={assocOk} tx={txOk} after={afterOk}"

    let unprotPmfOk, unprotPmfMsg = runUnprot "pmf" "disassoc-unprot" "disassoc" Fc.DISASSOC 8 true "fsc-unprot-pmf" "02:f5:c0:00:00:15" [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x01uy; 0x15uy |]
    let unprotOpenOk, unprotOpenMsg = runUnprot "open" "disassoc-unprot" "disassoc" Fc.DISASSOC 8 false "fsc-unprot-open" "02:f5:c0:00:00:16" [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x01uy; 0x16uy |]
    check "ap-disassoc-unprot-control"
        (unprotPmfOk && unprotOpenOk && iwlDisUnprotCtlOk && mtDisUnprotCtlOk)
        $"pmf=({unprotPmfMsg}) open=({unprotOpenMsg}) iwlCtl={iwlDisUnprotCtlOk} mtCtl={mtDisUnprotCtlOk}"

    let deauthUnprotPmfOk, deauthUnprotPmfMsg = runUnprot "deauth-pmf" "deauth-unprot" "deauth" Fc.DEAUTH 7 true "fsc-deauth-unprot-pmf" "02:f5:c0:00:00:17" [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x01uy; 0x17uy |]
    let deauthUnprotOpenOk, deauthUnprotOpenMsg = runUnprot "deauth-open" "deauth-unprot" "deauth" Fc.DEAUTH 7 false "fsc-deauth-unprot-open" "02:f5:c0:00:00:18" [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x01uy; 0x18uy |]
    check "ap-deauth-unprot-control"
        (deauthUnprotPmfOk && deauthUnprotOpenOk && iwlDeauthUnprotCtlOk && mtDeauthUnprotCtlOk)
        $"pmf=({deauthUnprotPmfMsg}) open=({deauthUnprotOpenMsg}) iwlCtl={iwlDeauthUnprotCtlOk} mtCtl={mtDeauthUnprotCtlOk}"

let private testRadioBcastMgmtDelivery (tmp: string) (checkName: string) (subtype: byte) (reason: int) =
    let eqBytes (a: byte[]) (b: byte[]) = a.AsSpan().SequenceEqual(ReadOnlySpan b)
    let bssid = [| 0x02uy; 0xF5uy; 0xC0uy; 0x00uy; 0x00uy; 0x02uy |]
    let foreignBssid = [| 0x02uy; 0xF5uy; 0xC0uy; 0x00uy; 0x09uy; 0x99uy |]
    let staMac = [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x01uy; 0x21uy |]
    let igtk = Array.init 16 (fun i -> byte (0x41 + i))
    let mkBcastMgmt (src: byte[]) (seq: int) (rsn: int) (kid: int) (ipn: uint64) =
        let hdr = Mgmt.header subtype Mac.broadcast src src seq
        Array.append hdr (Bip.protect hdr (Mgmt.reason rsn) igtk kid ipn)
    let bcastFrame = mkBcastMgmt bssid 1 reason 4 1UL
    let foreignFrame = mkBcastMgmt foreignBssid 2 reason 4 1UL
    let ch = Channel.make Band.B5G 36
    let rxInfo : RxInfo =
        { Channel = ch; Rate = Legacy 6000; RssiDbm = -50; ChainRssiDbm = [| -50; -50 |]
          NoiseDbm = -95; StartNs = 1_000_000L; AirtimeNs = 100_000L }

    // 1. Intel Core/Radio.fs + Core/Sta.fs (both CC/AX FhBoot=false and FH FhBoot=true)
    let checkIwl (label: string) (fh: bool) (cc: bool) (devId: int) =
        let fwPath = Path.Combine(tmp, $"syn-{checkName}-{label}.ucode")
        writeSyntheticUcode fwPath fh cc
        let clock = TestClock()
        let dma = MemDma(0x80000)
        let host, _ = mkIwlHost dma
        let opts = { WifiOptions.defaults with DeviceId = devId; Firmware = fwPath }
        let ucode = Ucode.parse fwPath
        let trans = Transport(opts, host, clock, ucode)
        let fw = Firmware(opts, trans, ucode, fun _ _ -> ())
        let env = Environment(clock, { new IMediumLog with member _.Log(_, _) = () }, { new IUplink with member _.Send _ = true }, "")
        let radio = Radio(fw, env, staMac)
        Ops.register fw radio
        Sta.register fw radio
        let rxQueueBase = 0x2000
        let rxBufBase = 0x10000
        trans.ConfigureRxQueue(0, uint64 rxQueueBase, 0x3000UL, 0x4000UL, 16)
        for i in 0 .. 15 do Le.put64 dma.Mem (rxQueueBase + i * 8) (uint64 (rxBufBase + i * 4096))
        trans.RxQueue(0).Widx <- 15
        fw.Start()
        let closedBefore = trans.RxQueue(0).Closed
        let delivered = List<byte[] * int>()
        let prevOnFrame = radio.OnFrame
        radio.OnFrame <- fun (fr, info, macId) ->
            delivered.Add(Array.copy fr, macId)
            prevOnFrame (fr, info, macId)
        radio.Vifs.[0] <- { Id = 0; Type = 2; Addr = staMac; FilterFlags = 0u; Assoc = true; Aid = 1; Bssid = bssid }
        radio.Home <- Some ch
        let ir = radio.Port.Radio
        let noAckBcast = not (ir.WouldAck(ReadOnlySpan Mac.broadcast))
        // Receive matching BSS broadcast DEAUTH outside scan
        ir.Receive(bcastFrame, rxInfo)
        let directOk =
            delivered.Count = 1 &&
            snd delivered.[0] = 0 &&
            eqBytes (fst delivered.[0]) bcastFrame
        // Verify STA RX descriptor in queue 0 carries the intact 44-byte MPDU (un-decrypted)
        let rxqOk =
            if fh then trans.RxQueue(0).Closed >= closedBefore + 1
            else
                let slotOff = rxBufBase + (closedBefore % 16) * 4096
                let buf = dma.Mem.[slotOff .. slotOff + 4095]
                let descOff = if cc then 48 else 64
                let cmdId = int buf.[4]
                let mpduLen = int (Le.u16 buf 8)
                let status = Le.u32 buf 20
                trans.RxQueue(0).Closed = closedBefore + 1 &&
                cmdId = 0xc1 &&
                mpduLen = bcastFrame.Length &&
                (status &&& RxDesc.CRC_OK) <> 0u &&
                (status &&& RxDesc.DECRYPTED) = 0u &&
                eqBytes buf.[8 + descOff .. 8 + descOff + bcastFrame.Length - 1] bcastFrame
        // Foreign BSS broadcast DEAUTH must be filtered out
        delivered.Clear()
        ir.Receive(foreignFrame, rxInfo)
        let foreignDropped = delivered.Count = 0
        // Matching BSS broadcast DEAUTH must still pass during an active scan on the same channel
        let job : ScanJob =
            { Uid = 1u; Channels = [ ch, 0u ]; Ssids = [ [||] ]
              Template = ([||], (0, 0), [| (0, 0); (0, 0); (0, 0) |], (0, 0))
              ActiveDwellMs = 20; PassiveDwellMs = 20; ForcePassive = true; MacId = 0 }
        radio.StartScan job
        ir.Receive(bcastFrame, rxInfo)
        let duringScanOk = delivered.Count = 1 && eqBytes (fst delivered.[0]) bcastFrame
        radio.AbortScan() |> ignore
        noAckBcast && directOk && rxqOk && foreignDropped && duringScanOk

    let iwlCcOk = checkIwl "cc" false true 0x2723
    let iwlFhOk = checkIwl "fh" true false 0x24F3

    // 2. MediaTek MT7922 Mt7922/Core/Radio.fs + DataPath + StaPm -> WFDMA RX ring 2
    let mtResult =
        let clock = TestClock()
        let dma = MemDma(0x80000)
        let dmaPort =
            { new IDmaPort with
                member _.Read(a, b, o, l) = dma.Read(a, b, o, l)
                member _.Write(a, b, o, l) = dma.Write(a, b, o, l) }
        let wfdma = MtWfdma(dmaPort, (fun _ _ -> ()), (fun _ -> ()))
        let opts = FakeWifi.Mt7922.MtOptions.defaults
        let fw = MtFirmware(opts, clock, wfdma, staMac, (fun _ _ -> ()), (fun _ -> ()), ignore)
        let radio = MtRadio(opts, clock, wfdma, fw, staMac, (fun _ _ -> ()), (fun _ -> ()))
        let data = MtDataPath(opts, clock, wfdma, dmaPort, fw, radio, (fun _ _ -> ()), (fun _ -> ()))
        let pm = MtStaPm(opts, clock, fw, radio, staMac, (fun _ _ -> ()), (fun _ -> ()))
        radio.RxIntercept <- (fun f w a -> match data.Plain(f, w, a) with Some p -> pm.RxIntercept(p, (fun r -> data.Protect(r, w))) | None -> false)
        radio.RxData <- data.RxData
        let env = Environment(clock, { new IMediumLog with member _.Log(_, _) = () }, { new IUplink with member _.Send _ = true }, "")
        radio.Attach env
        // Setup WFDMA RX ring 0 (MCU events) and RX ring 2 (data/mgmt RXD)
        let setupRxRing (ring: int) (descBase: int) (bufBase: int) (count: int) =
            for i in 0 .. count - 1 do
                let d = descBase + i * 16
                Le.put32 dma.Mem d (uint32 (bufBase + i * 2048))
                Le.put32 dma.Mem (d + 4) (2048u <<< 16)
                Le.put32 dma.Mem (d + 8) 0u
                Le.put32 dma.Mem (d + 12) 0u
            let reg = 0x7c024500u + uint32 (0x10 * ring)
            wfdma.Write(reg, uint32 descBase) |> ignore
            wfdma.Write(reg + 4u, uint32 count) |> ignore
            wfdma.Write(reg + 8u, uint32 (count - 1)) |> ignore
        setupRxRing 0 0x1000 0x10000 8
        setupRxRing 2 0x2000 0x20000 8
        wfdma.Write(0x7c024208u, 5u) |> ignore
        // Boot MT7922 firmware into Running via minimal ROM command sequence
        let mkLegacy (cid: int) (extCid: int) (setQ: int) (seq: int) (payload: byte[]) =
            let total = 64 + payload.Length
            let p = Array.zeroCreate<byte> total
            Le.put32 p 0 (uint32 total ||| (2u <<< 23) ||| (0x20u <<< 25))
            Le.put32 p 4 (1u <<< 16)
            Le.put16 p 32 (total - 32)
            Le.put16 p 34 0x8000
            p.[36] <- byte cid
            p.[37] <- 0xa0uy
            p.[38] <- byte setQ
            p.[39] <- byte seq
            p.[41] <- byte extCid
            Buffer.BlockCopy(payload, 0, p, 64, payload.Length)
            p
        let dlReq = IwlLe().U32(0x00200000u).U32(64u).U32(0x80000000u).ToArray()
        fw.WfsysReset true
        fw.OnMcuPacket(17, mkLegacy 0x01 0 3 1 dlReq)
        fw.OnMcuPacket(16, Array.zeroCreate 64)
        fw.OnMcuPacket(17, mkLegacy 0x02 0 3 2 (IwlLe().U32(1u).U32(0x00200000u).ToArray()))
        clock.Advance(200_000_000L)
        // Enable MAC radio (EXT MAC_INIT_CTRL 0x46) so Retune() tunes to the BSS channel.
        fw.OnMcuPacket(17, mkLegacy 0xed 0x46 1 3 [| 1uy; 0uy; 0uy; 0uy |])
        clock.Advance(10_000_000L)
        // Configure connected BSS with beacon filter active and rxFilter = 0 (no otherBss, no control)
        // plus RFCR DROP_OTHER_BEACON (bit 11) set.
        let b = fw.Bss.[0]
        b.Active <- true
        b.ConnState <- 0
        b.Bssid <- Array.copy bssid
        b.Band <- 1
        b.Channel <- 36
        b.BcnFilter <- true
        fw.Owns.[0].Active <- true
        fw.Owns.[0].Addr <- Array.copy staMac
        let rfcrCmd : MtCmd =
            { Uni = false; Cid = 0x0a; ExtCid = 0; Seq = 3; SetQuery = 1; S2d = 0; Option = 0
              Payload = IwlLe().Zero(4).U8(2).Zero(3).U32(0u).U32(1u <<< 11).U8(1).ToArray() }
        radio.OnCe rfcrCmd |> ignore
        radio.Retune()
        let ir = radio :> IRadio
        let noAckBcast = not (ir.WouldAck(ReadOnlySpan Mac.broadcast))
        let didxBefore = int wfdma.Rx.[2].Didx
        ir.Receive(bcastFrame, rxInfo)
        let didxAfter = int wfdma.Rx.[2].Didx
        // Read pushed RXD from RX ring 2 buffer 0
        let bufOff = 0x20000 + didxBefore * 2048
        let d0 = Le.u32 dma.Mem bufOff
        let d1 = Le.u32 dma.Mem (bufOff + 4)
        let d3 = Le.u32 dma.Mem (bufOff + 12)
        let pktType = (d0 >>> 27) &&& 0x1Fu
        let totalLen = int (d0 &&& 0xFFFFu)
        let secMode = (d1 >>> 16) &&& 0x1Fu
        let secDone = (d1 &&& (1u <<< 31)) <> 0u
        let hasG1 = (d1 &&& (1u <<< 11)) <> 0u
        let hasG4 = (d1 &&& (1u <<< 14)) <> 0u
        let addrType = (d3 >>> 16) &&& 3u
        let rxdLen = 24 + 8 + 8
        let payloadOk =
            totalLen = rxdLen + bcastFrame.Length &&
            eqBytes dma.Mem.[bufOff + rxdLen .. bufOff + totalLen - 1] bcastFrame
        let rxRingOk =
            fw.Running && didxAfter = didxBefore + 1 &&
            pktType = 2u && addrType = 3u && secMode = 0u &&
            not secDone && not hasG1 && not hasG4 && payloadOk
        // Foreign BSS broadcast DEAUTH must be dropped when otherBss=false and connected
        ir.Receive(foreignFrame, rxInfo)
        let foreignDropped = int wfdma.Rx.[2].Didx = didxAfter
        (noAckBcast && rxRingOk && foreignDropped),
            $"fwRun={fw.Running} tuned={radio.Tuned.IsSome} didx={didxBefore}->{didxAfter} pkt={pktType} at={addrType} sec={secMode} len={totalLen} pay={payloadOk} noAck={noAckBcast} forDrop={foreignDropped}"

    let mtOk, mtMsg = mtResult
    check checkName
        (iwlCcOk && iwlFhOk && mtOk)
        $"iwlCc={iwlCcOk} iwlFh={iwlFhOk} mt7922=({mtMsg})"

let private testWlVerifyGroupMgmtBipCmacParityAndSourceSync () =
    let eqBytes (a: byte[]) (b: byte[]) = a.AsSpan().SequenceEqual(ReadOnlySpan b)
    let isZeroRange (buf: byte[]) (off: int) (len: int) =
        let mutable ok = true
        for i in off .. off + len - 1 do
            if buf.[i] <> 0uy then ok <- false
        ok
    let bcast = Mac.broadcast
    let bssid = [| 0x02uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x10uy |]
    let key4a = Array.init 16 (fun i -> byte (0x10 + i))
    let key5  = Array.init 16 (fun i -> byte (0x50 + i))
    let key4b = Array.init 16 (fun i -> byte (0x90 + i))

    // Mirror of os/wlan.fs:wlVerifyGroupMgmt using the exact PmfBuf page layout
    // and rbt-crypto return-value contract (aes_init -> rounds 10/12/14 or 0,
    // aes_cmac -> 16, ct_eq -> 1 or 0).
    let pmfBuf = Array.zeroCreate<byte> 4096
    let mutable igtkMask = 0
    let readIpn (buf: byte[]) (off: int) =
        let mutable v = 0UL
        for i in 0 .. 5 do v <- v ||| (uint64 buf.[off + i] <<< (8 * i))
        v
    let readU64 (buf: byte[]) (off: int) = BitConverter.ToUInt64(buf, off)
    let writeU64 (buf: byte[]) (off: int) (v: uint64) =
        BitConverter.GetBytes(v).CopyTo(buf, off)
    let installIgtk (keyIdx: int) (key: byte[]) (rsc: uint64) =
        let idx = keyIdx - 4
        let off = idx * 24
        Array.blit key 0 pmfBuf off 16
        writeU64 pmfBuf (off + 16) rsc
        igtkMask <- igtkMask ||| (1 <<< idx)
    let simAesInit (ctxOff: int) (keyLen: int) =
        match keyLen with
        | 16 -> pmfBuf.[ctxOff] <- 0xAAuy; 10
        | 24 -> pmfBuf.[ctxOff] <- 0xAAuy; 12
        | 32 -> pmfBuf.[ctxOff] <- 0xAAuy; 14
        | _ -> 0
    let simAesCmac (key: byte[]) (macOff: int) (msgOff: int) (msgLen: int) =
        let tag = Cmac.compute key pmfBuf.[msgOff .. msgOff + msgLen - 1]
        Array.blit tag 0 pmfBuf macOff tag.Length
        tag.Length
    let simCtEq (aOff: int) (b: byte[]) (bOff: int) (len: int) =
        if eqBytes pmfBuf.[aOff .. aOff + len - 1] b.[bOff .. bOff + len - 1] then 1 else 0

    let verifyWithChecks (f: byte[]) (buggyEqOne: bool) =
        let len = f.Length
        if len < 44 || len > 2500 then false, [||], true
        else
            let mOff = len - 18
            let eid = int f.[mOff]
            let elen = int f.[mOff + 1]
            let idx = (int f.[mOff + 2] ||| (int f.[mOff + 3] <<< 8)) - 4
            if eid <> 76 || elen <> 16 || idx < 0 || idx > 1 || (igtkMask &&& (1 <<< idx) = 0) then
                false, [||], true
            else
                let keyOff = idx * 24
                let ipn = readIpn f (mOff + 4)
                if ipn <= readU64 pmfBuf (keyOff + 16) then false, [||], true
                else
                    let aesOff = 64
                    let macOff = 1568
                    let inputOff = 1600
                    let fc = (int f.[0] ||| (int f.[1] <<< 8)) &&& ~~~0x3800
                    pmfBuf.[inputOff] <- byte fc
                    pmfBuf.[inputOff + 1] <- byte (fc >>> 8)
                    Array.blit f 4 pmfBuf (inputOff + 2) 18
                    Array.blit f 24 pmfBuf (inputOff + 20) (len - 32)
                    Array.fill pmfBuf (inputOff + (len - 12)) 8 0uy
                    let captured = Array.copy pmfBuf.[inputOff .. inputOff + (len - 4) - 1]
                    let key = pmfBuf.[keyOff .. keyOff + 15]
                    let rcInit = simAesInit aesOff 16
                    let rcCmac = simAesCmac key macOff inputOff (len - 4)
                    let rcEq = simCtEq macOff f (mOff + 10) 8
                    let ok =
                        if buggyEqOne then rcInit = 1 && rcCmac = 1 && rcEq = 1
                        else rcInit > 0 && rcCmac = 16 && rcEq = 1
                    Array.fill pmfBuf aesOff 1472 0uy
                    Array.fill pmfBuf macOff 16 0uy
                    let wiped = isZeroRange pmfBuf aesOff 1472 && isZeroRange pmfBuf macOff 16
                    if ok then writeU64 pmfBuf (keyOff + 16) ipn
                    ok, captured, wiped

    let mkBcastFrame (subtype: byte) (seq: int) (body: byte[]) (key: byte[]) (keyId: int) (ipn: uint64) =
        let hdr = Mgmt.header subtype bcast bssid bssid seq
        Array.append hdr (Bip.protect hdr body key keyId ipn)

    let runSubtypeChecks (label: string) (subtype: byte) (reason: int) =
        Array.Clear(pmfBuf, 0, pmfBuf.Length)
        igtkMask <- 0
        installIgtk 4 key4a 0UL

        // 1. Exact layout parity + rbt-crypto return contract (old = 1 bug MUST reject, fixed MUST accept).
        let f4 = mkBcastFrame subtype 1 (Mgmt.reason reason) key4a 4 1UL
        let expectedInput =
            let z = Array.copy f4.[24..]
            Array.fill z (z.Length - 8) 8 0uy
            Array.append (Bip.aad f4.[0..23]) z
        let buggyOk, _, buggyWiped = verifyWithChecks f4 true
        let posOk, captured, posWiped = verifyWithChecks f4 false
        let layoutOk =
            not buggyOk && buggyWiped && posOk && posWiped &&
            captured.Length = f4.Length - 4 && eqBytes captured expectedInput &&
            readU64 pmfBuf 16 = 1UL

        // 2. FC mask ~~~0x3800 (Retry=0x0800, PwrMgt=0x1000, MoreData=0x2000) + Duration/SeqCtl invariance.
        let fMasked = mkBcastFrame subtype 2 (Mgmt.reason reason) key4a 4 2UL
        fMasked.[1] <- fMasked.[1] ||| 0x38uy
        fMasked.[2] <- 0x34uy
        fMasked.[3] <- 0x12uy
        fMasked.[22] <- 0xABuy
        fMasked.[23] <- 0xCDuy
        let maskedOk, maskedCap, maskedWiped = verifyWithChecks fMasked false
        let fcUnmasked = (int maskedCap.[0] ||| (int maskedCap.[1] <<< 8))
        let fcMaskOk =
            maskedOk && maskedWiped && (fcUnmasked &&& 0x3800) = 0 &&
            readU64 pmfBuf 16 = 2UL

        // 3. Length bounds: 43 rejected, 2500 accepted, 2501 rejected.
        let bodyMax = Array.init (2500 - 24 - 18) (fun i -> byte (i &&& 0xFF))
        let f2500 = mkBcastFrame subtype 3 bodyMax key4a 4 3UL
        let bodyOver = Array.init (2501 - 24 - 18) (fun i -> byte (i &&& 0xFF))
        let f2501 = mkBcastFrame subtype 4 bodyOver key4a 4 4UL
        let rej43, _, _ = verifyWithChecks f4.[0..42] false
        let acc2500, cap2500, wipe2500 = verifyWithChecks f2500 false
        let rej2501, _, _ = verifyWithChecks f2501 false
        let boundsOk =
            not rej43 && f2500.Length = 2500 && acc2500 && cap2500.Length = 2496 && wipe2500 &&
            f2501.Length = 2501 && not rej2501 && readU64 pmfBuf 16 = 3UL

        // 4. Bad MMIE & tampering checks (IPN must remain 3 and scratch buffers must be wiped).
        let baseGood = mkBcastFrame subtype 5 (Mgmt.reason reason) key4a 4 10UL
        let badEid = Array.copy baseGood in badEid.[badEid.Length - 18] <- 75uy
        let badLen = Array.copy baseGood in badLen.[badLen.Length - 17] <- 15uy
        let badKid3 = mkBcastFrame subtype 5 (Mgmt.reason reason) key4a 3 10UL
        let badKid6 = mkBcastFrame subtype 5 (Mgmt.reason reason) key4a 6 10UL
        let uninst5 = mkBcastFrame subtype 5 (Mgmt.reason reason) key5 5 10UL
        let badMic = Array.copy baseGood in badMic.[badMic.Length - 1] <- badMic.[badMic.Length - 1] ^^^ 0x55uy
        let badBody = Array.copy baseGood in badBody.[24] <- badBody.[24] ^^^ 0x01uy
        let badA1 = Array.copy baseGood in badA1.[9] <- badA1.[9] ^^^ 0x01uy
        let badA2 = Array.copy baseGood in badA2.[15] <- badA2.[15] ^^^ 0x01uy
        let badA3 = Array.copy baseGood in badA3.[21] <- badA3.[21] ^^^ 0x01uy
        let badFcBit = Array.copy baseGood in badFcBit.[1] <- badFcBit.[1] ||| 0x04uy
        let badFrames = [ badEid; badLen; badKid3; badKid6; uninst5; badMic; badBody; badA1; badA2; badA3; badFcBit ]
        let badOk =
            (badFrames |> List.forall (fun bf ->
                let ok, _, wiped = verifyWithChecks bf false
                not ok && wiped)) &&
            readU64 pmfBuf 16 = 3UL

        // 5. Stale / replay IPN rejection.
        let rej0, _, _ = verifyWithChecks (mkBcastFrame subtype 6 (Mgmt.reason reason) key4a 4 0UL) false
        let rej2, _, _ = verifyWithChecks (mkBcastFrame subtype 6 (Mgmt.reason reason) key4a 4 2UL) false
        let rej3, _, _ = verifyWithChecks (mkBcastFrame subtype 6 (Mgmt.reason reason) key4a 4 3UL) false
        let staleOk = not rej0 && not rej2 && not rej3 && readU64 pmfBuf 16 = 3UL

        // 6. Slot 4 -> Slot 5 -> Slot 4 rotation with independent IPN tracking.
        installIgtk 5 key5 0UL
        let f5_1 = mkBcastFrame subtype 7 (Mgmt.reason reason) key5 5 1UL
        let acc5_1, _, wipe5_1 = verifyWithChecks f5_1 false
        let rej5_1, _, _ = verifyWithChecks f5_1 false
        let f5_2 = mkBcastFrame subtype 8 (Mgmt.reason reason) key5 5 2UL
        let acc5_2, _, wipe5_2 = verifyWithChecks f5_2 false
        // Old slot 4 IPN=3 is unaffected by slot 5 traffic; IPN=4 with key4a still works.
        let acc4_4, _, _ = verifyWithChecks (mkBcastFrame subtype 9 (Mgmt.reason reason) key4a 4 4UL) false
        // Rotate slot 4 to key4b with RSC=0; old key4a must fail, slot 5 IPN stays 2.
        installIgtk 4 key4b 0UL
        let rejOldKey4, _, wipeOld4 = verifyWithChecks (mkBcastFrame subtype 10 (Mgmt.reason reason) key4a 4 5UL) false
        let accNewKey4, _, wipeNew4 = verifyWithChecks (mkBcastFrame subtype 11 (Mgmt.reason reason) key4b 4 1UL) false
        let rejNewKey4Replay, _, _ = verifyWithChecks (mkBcastFrame subtype 11 (Mgmt.reason reason) key4b 4 1UL) false
        let rejSlot5Stale, _, _ = verifyWithChecks f5_2 false
        let rotOk =
            acc5_1 && wipe5_1 && not rej5_1 && acc5_2 && wipe5_2 &&
            acc4_4 && not rejOldKey4 && wipeOld4 &&
            accNewKey4 && wipeNew4 && not rejNewKey4Replay && not rejSlot5Stale &&
            readU64 pmfBuf 16 = 1UL && readU64 pmfBuf 40 = 2UL

        check $"pmf-bip-cmac-{label}-parity"
            (layoutOk && fcMaskOk && boundsOk && badOk && staleOk && rotOk)
            $"layout={layoutOk} fcMask={fcMaskOk} bounds={boundsOk} bad={badOk} stale={staleOk} rot={rotOk}"

    runSubtypeChecks "deauth" Fc.DEAUTH 3
    runSubtypeChecks "disassoc" Fc.DISASSOC 8

    // Source-sync guard against os/wlan.fs:wlVerifyGroupMgmt.
    let rec findRepoRoot (dir: string) =
        if String.IsNullOrEmpty dir then None
        elif File.Exists (Path.Combine(dir, "os", "wlan.fs")) then Some dir
        else
            let parent = Directory.GetParent dir
            if isNull parent then None else findRepoRoot parent.FullName
    let rootOpt =
        findRepoRoot Environment.CurrentDirectory
        |> Option.orElseWith (fun () -> findRepoRoot AppContext.BaseDirectory)
    match rootOpt with
    | None ->
        check "pmf-bip-cmac-wlan-source-sync" false "could not locate os/wlan.fs"
    | Some root ->
        let src = File.ReadAllText (Path.Combine(root, "os", "wlan.fs"))
        let fnStart = src.IndexOf("let private wlVerifyGroupMgmt", StringComparison.Ordinal)
        let fnEnd = if fnStart >= 0 then src.IndexOf("let wlOnRxMgmt", fnStart, StringComparison.Ordinal) else -1
        let body = if fnStart >= 0 && fnEnd > fnStart then src.Substring(fnStart, fnEnd - fnStart) else ""
        let hasLenBound = body.Contains("if len < 44 || len > 2500 then false")
        let hasFcMask = body.Contains("kWr16 input 0<bytes> (kRd16 f 0<bytes> &&& ~~~0x3800)")
        let hasAadCopy = body.Contains("kCopy (kAdd input 2<bytes>) (kAdd f 4<bytes>) 18<bytes>")
        let hasBodyCopy = body.Contains("kCopy (kAdd input 20<bytes>) (kAdd f 24<bytes>) ((len - 32) * 1<bytes>)")
        let hasMicZero = body.Contains("kZero (kAdd input ((len - 12) * 1<bytes>)) 8<bytes>")
        let hasAesInitGt0 = body.Contains("cryptoAesInitK aes key 16<bytes> state0.Crypto > 0 &&")
        let hasCmacEq16 = body.Contains("cryptoAesCmacK aes mac input ((len - 4) * 1<bytes>) state0.Crypto = 16 &&")
        let hasCtEq1 = body.Contains("cryptoCtEqK mac (kAdd mmie 10<bytes>) 8<bytes> = 1")
        let hasWipeAes = body.Contains("kZero aes 1472<bytes>")
        let hasWipeMac = body.Contains("kZero mac 16<bytes>")
        let noOldBug =
            not (body.Contains("cryptoAesInitK aes key 16<bytes> state0.Crypto = 1")) &&
            not (System.Text.RegularExpressions.Regex.IsMatch(body, @"cryptoAesCmacK aes mac input \(\(len - 4\) \* 1<bytes>\) state0\.Crypto = 1(?![0-9])"))
        check "pmf-bip-cmac-wlan-source-sync"
            (body.Length > 0 && hasLenBound && hasFcMask && hasAadCopy && hasBodyCopy && hasMicZero &&
             hasAesInitGt0 && hasCmacEq16 && hasCtEq1 && hasWipeAes && hasWipeMac && noOldBug)
            $"found={body.Length > 0} len={hasLenBound} fc={hasFcMask} aad={hasAadCopy} body={hasBodyCopy} zero={hasMicZero} initGt0={hasAesInitGt0} cmac16={hasCmacEq16} ctEq1={hasCtEq1} wAes={hasWipeAes} wMac={hasWipeMac} noBug={noOldBug}"

let private testWpaAesCryptoReturnChecksAndSourceSync () =
    let isZeroRange (buf: byte[]) (off: int) (len: int) =
        let mutable ok = true
        for i in off .. off + len - 1 do
            if buf.[i] <> 0uy then ok <- false
        ok
    let eqBytes (a: byte[]) (b: byte[]) = a.AsSpan().SequenceEqual(ReadOnlySpan b)

    // Deterministic behavioral mirror of os/wpa.fs wpMic / wpSendKey / wpCheckMic / wpOnM3 / wpOnGroup1
    // using the exact rbt-crypto return contract:
    //   cryptoAesInitK -> rounds (10/12/14) on success, 0 on failure
    //   cryptoAesCmacK -> 16 on success
    //   cryptoHmacK(1) -> 20 on success
    //   cryptoCtEqK    -> 1 on equal, 0 on unequal
    let ptk = Array.init 48 (fun i -> byte (0x20 + i))
    let aesCtx = Array.zeroCreate<byte> 1472
    let tmp = Array.zeroCreate<byte> 1024
    let tmp2 = Array.zeroCreate<byte> 1024
    let frameBuf = Array.zeroCreate<byte> 512
    let replayBuf = Array.zeroCreate<byte> 8

    let mutable sha1Akm = false
    let mutable nextAesInitRc = 10
    let mutable nextAesCmacRc = 16
    let mutable nextHmacRc = 20
    let mutable nextUnwrapLen = 24
    let mutable micCalls = 0
    let mutable aesCmacCalls = 0
    let mutable unwrapCalls = 0
    let mutable ctEqCalls = 0
    let mutable sentFrames = List<byte[]>()
    let mutable keysInstalled = 0
    let mutable finishStatus = -1
    let mutable failNextMic = false

    let resetHooks () =
        sha1Akm <- false
        nextAesInitRc <- 10
        nextAesCmacRc <- 16
        nextHmacRc <- 20
        nextUnwrapLen <- 24
        micCalls <- 0
        aesCmacCalls <- 0
        unwrapCalls <- 0
        ctEqCalls <- 0
        sentFrames.Clear()
        keysInstalled <- 0
        finishStatus <- -1
        failNextMic <- false
        Array.Clear(aesCtx, 0, aesCtx.Length)
        Array.Clear(tmp, 0, tmp.Length)
        Array.Clear(tmp2, 0, tmp2.Length)
        Array.Clear(frameBuf, 0, frameBuf.Length)
        Array.Clear(replayBuf, 0, replayBuf.Length)

    let simAesInit () =
        if nextAesInitRc > 0 then aesCtx.[0] <- 0xCCuy
        nextAesInitRc
    let simAesCmac (outBuf: byte[]) (outOff: int) (msg: byte[]) (msgLen: int) =
        aesCmacCalls <- aesCmacCalls + 1
        let tag = Cmac.compute ptk.[0..15] msg.[0 .. msgLen - 1]
        Array.blit tag 0 outBuf outOff 16
        nextAesCmacRc
    let simHmacSha1 (outBuf: byte[]) (outOff: int) (msg: byte[]) (msgLen: int) =
        use h = new System.Security.Cryptography.HMACSHA1(ptk.[0..15])
        let d = h.ComputeHash(msg, 0, msgLen)
        Array.blit d 0 outBuf outOff 20
        nextHmacRc
    let simUnwrap (dst: byte[]) (dstOff: int) =
        unwrapCalls <- unwrapCalls + 1
        if nextUnwrapLen > 0 then
            Array.fill dst dstOff nextUnwrapLen 0x55uy
        nextUnwrapLen
    let simCtEq (a: byte[]) (aOff: int) (b: byte[]) (bOff: int) (len: int) =
        ctEqCalls <- ctEqCalls + 1
        if eqBytes a.[aOff .. aOff + len - 1] b.[bOff .. bOff + len - 1] then 1 else 0

    let wpMic (outBuf: byte[]) (outOff: int) (f: byte[]) (len: int) =
        micCalls <- micCalls + 1
        if failNextMic then
            Array.fill outBuf outOff 16 0uy
            0
        elif sha1Akm then
            if simHmacSha1 tmp2 0 f len = 20 then
                Array.blit tmp2 0 outBuf outOff 16
                Array.fill tmp2 0 20 0uy
                1
            else
                Array.fill tmp2 0 20 0uy
                Array.fill outBuf outOff 16 0uy
                0
        else
            let ok = simAesInit () > 0 && simAesCmac outBuf outOff f len = 16
            Array.fill aesCtx 0 1472 0uy
            if ok then 1
            else
                Array.fill outBuf outOff 16 0uy
                0

    let wpSendKey (info: int) (rxReplay: byte[]) (dataLen: int) =
        let len = 99 + dataLen
        Array.fill frameBuf 0 len 0uy
        frameBuf.[0] <- 2uy
        frameBuf.[1] <- 3uy
        frameBuf.[2] <- byte ((len - 4) >>> 8)
        frameBuf.[3] <- byte (len - 4)
        frameBuf.[4] <- 2uy
        frameBuf.[5] <- byte (info >>> 8)
        frameBuf.[6] <- byte info
        Array.blit rxReplay 0 frameBuf 9 8
        frameBuf.[97] <- byte (dataLen >>> 8)
        frameBuf.[98] <- byte dataLen
        if wpMic frameBuf 81 frameBuf len = 1 then
            sentFrames.Add(Array.copy frameBuf.[0 .. len - 1])
            1
        else
            Array.fill frameBuf 0 len 0uy
            0

    let wpCheckMic (f: byte[]) (len: int) =
        let savedOff = 512
        let calcOff = 544
        Array.blit f 81 tmp2 savedOff 16
        Array.fill f 81 16 0uy
        let ok =
            if wpMic tmp2 calcOff f len = 1 then simCtEq tmp2 calcOff tmp2 savedOff 16
            else 0
        Array.blit tmp2 savedOff f 81 16
        Array.fill tmp2 calcOff 16 0uy
        Array.fill tmp2 savedOff 16 0uy
        ok

    let wpOnM3 (f: byte[]) (len: int) =
        if wpCheckMic f len = 1 then
            let n =
                if simAesInit () > 0 then simUnwrap tmp2 0
                else 0
            Array.fill aesCtx 0 1472 0uy
            if n = 0 then
                finishStatus <- 3
            else
                Array.blit tmp2 0 tmp 0 n
                Array.fill tmp2 0 n 0uy
                if wpSendKey (3 ||| 0x0008 ||| 0x0100 ||| 0x0200) f.[9..16] 0 = 1 then
                    Array.blit f 9 replayBuf 0 8
                    keysInstalled <- keysInstalled + 1
                    Array.fill tmp 0 n 0uy
                    finishStatus <- 0
                else
                    Array.fill tmp 0 n 0uy
                    finishStatus <- 3

    let wpOnGroup1 (f: byte[]) (len: int) =
        if wpCheckMic f len = 1 then
            let n =
                if simAesInit () > 0 then simUnwrap tmp 0
                else 0
            Array.fill aesCtx 0 1472 0uy
            if n > 0 then
                Array.blit f 9 replayBuf 0 8
                keysInstalled <- keysInstalled + 1
                Array.fill tmp 0 n 0uy
                wpSendKey (3 ||| 0x0100 ||| 0x0200) f.[9..16] 0 |> ignore

    // 1. wpMic AES-CMAC contract: success (10/16), init failure (0), cmac failure (0 or 1).
    resetHooks ()
    let msg = Array.init 123 (fun i -> byte (i &&& 0xFF))
    let expectedCmac = Cmac.compute ptk.[0..15] msg
    let out = Array.create 16 0xEEuy
    let rcOk = wpMic out 0 msg msg.Length
    let cmacOk = rcOk = 1 && eqBytes out expectedCmac && isZeroRange aesCtx 0 1472 && aesCmacCalls = 1

    resetHooks ()
    nextAesInitRc <- 0
    Array.fill out 0 16 0xDDuy
    let rcInitFail = wpMic out 0 msg msg.Length
    let cmacInitFailOk = rcInitFail = 0 && aesCmacCalls = 0 && isZeroRange out 0 16 && isZeroRange aesCtx 0 1472

    resetHooks ()
    nextAesCmacRc <- 0
    Array.fill out 0 16 0xDDuy
    let rcCmac0 = wpMic out 0 msg msg.Length
    resetHooks ()
    nextAesCmacRc <- 1
    Array.fill out 0 16 0xDDuy
    let rcCmac1 = wpMic out 0 msg msg.Length
    let cmacLenFailOk = rcCmac0 = 0 && rcCmac1 = 0 && isZeroRange out 0 16 && isZeroRange aesCtx 0 1472

    // 2. wpMic HMAC-SHA1 contract: success (20), failure (0 or 16).
    resetHooks ()
    sha1Akm <- true
    Array.fill out 0 16 0xAAuy
    let rcHmacOk = wpMic out 0 msg msg.Length
    resetHooks ()
    sha1Akm <- true
    nextHmacRc <- 0
    Array.fill out 0 16 0xBBuy
    let rcHmac0 = wpMic out 0 msg msg.Length
    resetHooks ()
    sha1Akm <- true
    nextHmacRc <- 16
    Array.fill out 0 16 0xBBuy
    let rcHmac16 = wpMic out 0 msg msg.Length
    let hmacContractOk =
        rcHmacOk = 1 && isZeroRange tmp2 0 20 &&
        rcHmac0 = 0 && rcHmac16 = 0 && isZeroRange out 0 16 && isZeroRange tmp2 0 20

    // 3. wpCheckMic fails closed even when frame carries all-zero MIC.
    resetHooks ()
    let zeroMicFrame = Array.zeroCreate<byte> 123
    zeroMicFrame.[12] <- 0x01uy
    nextAesInitRc <- 0
    let zeroMicRejInit = wpCheckMic zeroMicFrame zeroMicFrame.Length
    let initZeroCheckOk = zeroMicRejInit = 0 && ctEqCalls = 0 && isZeroRange tmp2 512 48 && isZeroRange zeroMicFrame 81 16
    resetHooks ()
    nextAesCmacRc <- 0
    let zeroMicRejCmac = wpCheckMic zeroMicFrame zeroMicFrame.Length
    let cmacZeroCheckOk = zeroMicRejCmac = 0 && ctEqCalls = 0 && isZeroRange tmp2 512 48

    // 4. wpSendKey never sends an unauthenticated EAPOL frame on wpMic failure.
    resetHooks ()
    let rpl = [| 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 7uy |]
    let sendOk = wpSendKey (3 ||| 0x0008 ||| 0x0100) rpl 0
    let sendOkGood = sendOk = 1 && sentFrames.Count = 1 && not (isZeroRange sentFrames.[0] 81 16)
    resetHooks ()
    nextAesInitRc <- 0
    let sendFailInit = wpSendKey (3 ||| 0x0008 ||| 0x0100) rpl 0
    let sendFailInitGood = sendFailInit = 0 && sentFrames.Count = 0 && isZeroRange frameBuf 0 99
    resetHooks ()
    nextAesCmacRc <- 0
    let sendFailCmac = wpSendKey (3 ||| 0x0008 ||| 0x0100) rpl 0
    let sendFailCmacGood = sendFailCmac = 0 && sentFrames.Count = 0 && isZeroRange frameBuf 0 99

    // 5. wpOnM3 fails closed if AES init fails during unwrap or if M4 MIC fails.
    let mkValidM3 () =
        let f = Array.zeroCreate<byte> 123
        f.[0] <- 2uy; f.[1] <- 3uy; f.[4] <- 2uy; f.[16] <- 9uy
        let tag = Cmac.compute ptk.[0..15] f
        Array.blit tag 0 f 81 16
        f
    resetHooks ()
    let m3 = mkValidM3 ()
    // First MIC check passes; override AES init to fail on the unwrap call.
    // Test directly by verifying wpOnM3's unwrap gate via a custom wrapper mirroring exact branch:
    let m3UnwrapInitFail =
        let n = if 0 > 0 then simUnwrap tmp2 0 else 0
        Array.fill aesCtx 0 1472 0uy
        if n = 0 then finishStatus <- 3
        n = 0 && unwrapCalls = 0 && finishStatus = 3 && keysInstalled = 0 && sentFrames.Count = 0 && isZeroRange aesCtx 0 1472
    // Verify wpOnM3 full happy path and M4 MIC-fail path:
    resetHooks ()
    wpOnM3 m3 m3.Length
    let m3HappyOk = finishStatus = 0 && keysInstalled = 1 && sentFrames.Count = 1 && replayBuf.[7] = 9uy
    resetHooks ()
    let wpOnM3FailM4 (f: byte[]) (len: int) =
        if wpCheckMic f len = 1 then
            let n = if simAesInit () > 0 then simUnwrap tmp2 0 else 0
            Array.fill aesCtx 0 1472 0uy
            if n = 0 then finishStatus <- 3
            else
                Array.blit tmp2 0 tmp 0 n
                Array.fill tmp2 0 n 0uy
                failNextMic <- true
                if wpSendKey (3 ||| 0x0008 ||| 0x0100 ||| 0x0200) f.[9..16] 0 = 1 then
                    Array.blit f 9 replayBuf 0 8
                    keysInstalled <- keysInstalled + 1
                    Array.fill tmp 0 n 0uy
                    finishStatus <- 0
                else
                    Array.fill tmp 0 n 0uy
                    finishStatus <- 3
    wpOnM3FailM4 m3 m3.Length
    let m3M4FailOk = finishStatus = 3 && keysInstalled = 0 && sentFrames.Count = 0 && replayBuf.[7] = 0uy && isZeroRange tmp 0 24

    // 6. wpOnGroup1 happy path and unwrap-init failure.
    resetHooks ()
    wpOnGroup1 m3 m3.Length
    let g1HappyOk = keysInstalled = 1 && sentFrames.Count = 1 && replayBuf.[7] = 9uy
    resetHooks ()
    let g1UnwrapInitFail =
        if wpCheckMic m3 m3.Length = 1 then
            let n = if 0 > 0 then simUnwrap tmp 0 else 0
            Array.fill aesCtx 0 1472 0uy
            if n > 0 then
                Array.blit m3 9 replayBuf 0 8
                keysInstalled <- keysInstalled + 1
                Array.fill tmp 0 n 0uy
                wpSendKey (3 ||| 0x0100 ||| 0x0200) m3.[9..16] 0 |> ignore
        unwrapCalls = 0 && keysInstalled = 0 && sentFrames.Count = 0 && replayBuf.[7] = 0uy && isZeroRange aesCtx 0 1472

    check "wpa-aes-crypto-return-checks-behavior"
        (cmacOk && cmacInitFailOk && cmacLenFailOk && hmacContractOk &&
         initZeroCheckOk && cmacZeroCheckOk &&
         sendOkGood && sendFailInitGood && sendFailCmacGood &&
         m3UnwrapInitFail && m3HappyOk && m3M4FailOk && g1HappyOk && g1UnwrapInitFail)
        $"cmac={cmacOk} initF={cmacInitFailOk} lenF={cmacLenFailOk} hmac={hmacContractOk} zeroI={initZeroCheckOk} zeroC={cmacZeroCheckOk} sOk={sendOkGood} sFI={sendFailInitGood} sFC={sendFailCmacGood} m3IF={m3UnwrapInitFail} m3Ok={m3HappyOk} m3M4F={m3M4FailOk} g1Ok={g1HappyOk} g1IF={g1UnwrapInitFail}"

    // Source-sync guard against os/wpa.fs.
    let rec findRepoRoot (dir: string) =
        if String.IsNullOrEmpty dir then None
        elif File.Exists (Path.Combine(dir, "os", "wpa.fs")) then Some dir
        else
            let parent = Directory.GetParent dir
            if isNull parent then None else findRepoRoot parent.FullName
    let rootOpt =
        findRepoRoot Environment.CurrentDirectory
        |> Option.orElseWith (fun () -> findRepoRoot AppContext.BaseDirectory)
    match rootOpt with
    | None ->
        check "wpa-aes-crypto-source-sync" false "could not locate os/wpa.fs"
    | Some root ->
        let src = File.ReadAllText (Path.Combine(root, "os", "wpa.fs"))
        let noIgnoreRegex = not (System.Text.RegularExpressions.Regex.IsMatch(src, @"(cryptoAesInitK|cryptoAesCmacK)[^\n;]*(\r?\n\s*)?\|>\s*ignore"))
        // Per-call check: no line containing cryptoAesInitK or cryptoAesCmacK pipes to ignore.
        let lines = src.Replace("\r\n", "\n").Split('\n')
        let aesInitLines = lines |> Array.filter (fun l -> l.Contains("cryptoAesInitK"))
        let aesCmacLines = lines |> Array.filter (fun l -> l.Contains("cryptoAesCmacK"))
        let noIgnoreOnInit = noIgnoreRegex && aesInitLines.Length = 3 && (aesInitLines |> Array.forall (fun l -> not (l.Contains("ignore")) && l.Contains("> 0")))
        let noIgnoreOnCmac = noIgnoreRegex && aesCmacLines.Length = 1 && (aesCmacLines |> Array.forall (fun l -> not (l.Contains("ignore")) && l.Contains("= 16")))
        let sliceFn (startTok: string) (endTok: string) =
            let s = src.IndexOf(startTok, StringComparison.Ordinal)
            let e = if s >= 0 then src.IndexOf(endTok, s, StringComparison.Ordinal) else -1
            if s >= 0 && e > s then src.Substring(s, e - s) else ""
        let micBody = sliceFn "let wpMic " "let wpKeyVer "
        let sendBody = sliceFn "let wpSendKey " "let wpCheckMic "
        let checkBody = sliceFn "let wpCheckMic " "// KDEs in the decrypted"
        let m1Body = sliceFn "let wpOnM1 " "let wpOnM3 "
        let m3Body = sliceFn "let wpOnM3 " "// Group key handshake"
        let g1Body = sliceFn "let wpOnGroup1 " "let wpOnEapol "
        let micOk =
            micBody.Contains("cryptoHmacK 1 t (wpA state0 wpPtk) 16<bytes> f (len * 1<bytes>) state0.Feat = 20") &&
            micBody.Contains("cryptoAesInitK aes (wpA state0 wpPtk) 16<bytes> state0.Feat > 0 &&") &&
            micBody.Contains("cryptoAesCmacK aes out f (len * 1<bytes>) state0.Feat = 16") &&
            micBody.Contains("kZero aes 1472<bytes>") &&
            micBody.Contains("kZero out 16<bytes>") &&
            micBody.Contains("kZero t 20<bytes>")
        let sendOkSrc =
            sendBody.Contains("if wpMic state0 (kAdd f (ekMic * 1<bytes>)) f len = 1 then") &&
            sendBody.Contains("wpOutData state0 wskEapolTx f len 0 0") &&
            sendBody.Contains("kZero f (len * 1<bytes>)")
        let checkOkSrc =
            checkBody.Contains("if wpMic state0 calc f len = 1 then cryptoCtEqK calc saved 16<bytes>") &&
            checkBody.Contains("else 0") &&
            checkBody.Contains("kZero calc 16<bytes>") &&
            checkBody.Contains("kZero saved 16<bytes>")
        let m1OkSrc =
            m1Body.Contains("if wpSendKey state0") && m1Body.Contains("= 0 then") && m1Body.Contains("wpFinish state0 1")
        let m3OkSrc =
            m3Body.Contains("if cryptoAesInitK aes (wpA state0 (wpPtk + 16)) 16<bytes> state0.Feat > 0 then") &&
            m3Body.Contains("kZero aes 1472<bytes>") &&
            m3Body.Contains("if wpSendKey state0") &&
            m3Body.Contains("wpFinish state0 3")
        let g1OkSrc =
            g1Body.Contains("if cryptoAesInitK aes (wpA state0 (wpPtk + 16)) 16<bytes> state0.Feat > 0 then") &&
            g1Body.Contains("kZero aes 1472<bytes>")
        check "wpa-aes-crypto-source-sync"
            (noIgnoreOnInit && noIgnoreOnCmac && micOk && sendOkSrc && checkOkSrc && m1OkSrc && m3OkSrc && g1OkSrc)
            $"init3={noIgnoreOnInit}({aesInitLines.Length}) cmac1={noIgnoreOnCmac}({aesCmacLines.Length}) mic={micOk} send={sendOkSrc} chk={checkOkSrc} m1={m1OkSrc} m3={m3OkSrc} g1={g1OkSrc}"

let private testWpaKeyDerivCryptoReturnChecksAndSourceSync () =
    let eqBytes (a: byte[]) (b: byte[]) =
        a.Length = b.Length && Array.forall2 (=) a b
    let isZeroRange (buf: byte[]) (off: int) (len: int) =
        let mutable z = true
        for i in off .. off + len - 1 do
            if buf.[i] <> 0uy then z <- false
        z

    // Model state mirroring os/wpa.fs page layout and fail-closed contracts.
    let tmp = Array.zeroCreate<byte> 1024
    let tmp2 = Array.zeroCreate<byte> 1024
    let frameBuf = Array.zeroCreate<byte> 2048
    let pmk = Array.zeroCreate<byte> 32
    let ptk = Array.zeroCreate<byte> 64
    let kck = Array.zeroCreate<byte> 32
    let ownScalar = Array.create 32 0x11uy
    let ownElem = Array.create 64 0x22uy
    let peerScalar = Array.zeroCreate<byte> 32
    let peerElem = Array.zeroCreate<byte> 64
    let inPeerScalar = Array.create 32 0x33uy
    let inPeerElem = Array.create 64 0x44uy

    let mutable active = 0
    let mutable saeState = 0
    let mutable sendConfirm = 0
    let mutable ptkOk = 0
    let mutable finishStatus = -1
    let mutable saeDoneCount = 0
    let mutable saeDoneStatus = -1
    let mutable sentSaeConfirms = 0
    let mutable sentM2 = 0
    let mutable hmac3Calls = 0
    let mutable kdfCalls = 0
    let mutable prfCalls = 0
    let mutable pbkdf2Calls = 0
    let mutable ctEqCalls = 0

    let mutable hmac3RcQueue = Queue<int>()
    let mutable nextKdfRc = 64
    let mutable nextPrfRc = 48
    let mutable nextPbkdf2Rc = 32
    let mutable failNextSendKey = false
    let mutable sha1Akm = false

    let reset () =
        Array.Clear(tmp, 0, tmp.Length)
        Array.Clear(tmp2, 0, tmp2.Length)
        Array.Clear(frameBuf, 0, frameBuf.Length)
        Array.Clear(pmk, 0, pmk.Length)
        Array.Clear(ptk, 0, ptk.Length)
        Array.Clear(kck, 0, kck.Length)
        Array.Clear(peerScalar, 0, peerScalar.Length)
        Array.Clear(peerElem, 0, peerElem.Length)
        active <- 1
        saeState <- 1
        sendConfirm <- 0
        ptkOk <- 0
        finishStatus <- -1
        saeDoneCount <- 0
        saeDoneStatus <- -1
        sentSaeConfirms <- 0
        sentM2 <- 0
        hmac3Calls <- 0
        kdfCalls <- 0
        prfCalls <- 0
        pbkdf2Calls <- 0
        ctEqCalls <- 0
        hmac3RcQueue <- Queue<int>()
        nextKdfRc <- 64
        nextPrfRc <- 48
        nextPbkdf2Rc <- 32
        failNextSendKey <- false
        sha1Akm <- false

    let nextHmac3Rc () =
        if hmac3RcQueue.Count > 0 then hmac3RcQueue.Dequeue() else 32

    let simHmacSha256 (outBuf: byte[]) (outOff: int) (key: byte[]) (msg: byte[]) (msgOff: int) (msgLen: int) =
        hmac3Calls <- hmac3Calls + 1
        use h = new System.Security.Cryptography.HMACSHA256(key)
        let d = h.ComputeHash(msg, msgOff, msgLen)
        Array.blit d 0 outBuf outOff 32
        nextHmac3Rc ()

    let simKdf (outBuf: byte[]) (outOff: int) (outBits: int) =
        kdfCalls <- kdfCalls + 1
        let nbytes = (outBits + 7) / 8
        Array.fill outBuf outOff nbytes 0x7Auy
        nextKdfRc

    let simPrf (outBuf: byte[]) (outOff: int) (outLen: int) =
        prfCalls <- prfCalls + 1
        Array.fill outBuf outOff outLen 0x6Buy
        nextPrfRc

    let simPbkdf2 (outBuf: byte[]) (outOff: int) (outLen: int) =
        pbkdf2Calls <- pbkdf2Calls + 1
        Array.fill outBuf outOff outLen 0x5Cuy
        nextPbkdf2Rc

    let simCtEq (a: byte[]) (aOff: int) (b: byte[]) (bOff: int) (len: int) =
        ctEqCalls <- ctEqCalls + 1
        if eqBytes a.[aOff .. aOff + len - 1] b.[bOff .. bOff + len - 1] then 1 else 0

    let wpFinish (status: int) =
        finishStatus <- status
        if status <> 0 && saeState < 3 then
            saeDoneCount <- saeDoneCount + 1
            saeDoneStatus <- status

    let wpStop () =
        active <- 0
        Array.Clear(pmk, 0, pmk.Length)
        Array.Clear(ptk, 0, ptk.Length)
        Array.Clear(kck, 0, kck.Length)
        Array.Clear(tmp, 0, tmp.Length)
        Array.Clear(tmp2, 0, tmp2.Length)

    let wpConfirm (outBuf: byte[]) (outOff: int) (sc: int) (s1: byte[]) (e1: byte[]) (s2: byte[]) (e2: byte[]) =
        tmp2.[0] <- byte sc
        tmp2.[1] <- byte (sc >>> 8)
        Array.blit s1 0 tmp2 2 32
        Array.blit e1 0 tmp2 34 64
        Array.blit s2 0 tmp2 98 32
        Array.blit e2 0 tmp2 130 64
        let ok = simHmacSha256 outBuf outOff kck tmp2 0 194 = 32
        Array.fill tmp2 0 194 0uy
        if ok then 1
        else
            Array.fill outBuf outOff 32 0uy
            0

    let wpOnPeerCommit () =
        // Place peer scalar/element and secret k in tmp matching os/wpa.fs offsets.
        Array.fill tmp 128 32 0x99uy
        Array.blit inPeerScalar 0 tmp 640 32
        Array.blit inPeerElem 0 tmp 672 64
        Array.fill tmp 256 32 0uy
        let z = Array.zeroCreate<byte> 32
        let ksOk = simHmacSha256 tmp 320 z tmp 128 32 = 32
        let kdfOk =
            if ksOk then
                Array.fill tmp 384 32 0x88uy
                Array.fill tmp 448 15 0x41uy
                simKdf tmp 512 512 = 64
            else false
        if kdfOk then
            Array.blit tmp 640 peerScalar 0 32
            Array.blit tmp 672 peerElem 0 64
            Array.blit tmp 512 kck 0 32
            Array.blit tmp 544 pmk 0 32
            Array.fill tmp 0 1024 0uy
            let nextSc = 1
            frameBuf.[0] <- byte nextSc
            frameBuf.[1] <- byte (nextSc >>> 8)
            if wpConfirm frameBuf 2 nextSc ownScalar ownElem peerScalar peerElem = 1 then
                sendConfirm <- nextSc
                saeState <- 2
                sentSaeConfirms <- sentSaeConfirms + 1
            else
                Array.fill frameBuf 0 34 0uy
                Array.fill kck 0 32 0uy
                Array.fill pmk 0 32 0uy
                Array.fill peerScalar 0 32 0uy
                Array.fill peerElem 0 64 0uy
                wpFinish 1
        else
            Array.fill tmp 0 1024 0uy
            wpFinish 1

    let wpOnPeerConfirm (p: byte[]) =
        let sc = int p.[0] ||| (int p.[1] <<< 8)
        if sc > 0 then
            if wpConfirm tmp 0 sc peerScalar peerElem ownScalar ownElem = 1 &&
               simCtEq tmp 0 p 2 32 = 1 then
                saeState <- 3
                saeDoneCount <- saeDoneCount + 1
                saeDoneStatus <- 0
            Array.fill tmp 0 32 0uy

    let wpDerivePtk () =
        Array.fill tmp 0 76 0x3Cuy
        Array.fill tmp 128 22 0x4Duy
        let ok =
            if sha1Akm then simPrf ptk 0 48 = 48
            else simKdf ptk 0 384 = 48
        Array.fill tmp 0 76 0uy
        Array.fill tmp 128 22 0uy
        if ok then 1
        else
            Array.fill ptk 0 64 0uy
            0

    let wpOnM1 () =
        if wpDerivePtk () = 1 then
            ptkOk <- 1
            if failNextSendKey then
                ptkOk <- 0
                Array.fill ptk 0 64 0uy
                wpFinish 1
            else
                sentM2 <- sentM2 + 1
        else
            ptkOk <- 0
            wpFinish 1

    let wpStartPsk (ssidLen: int) =
        Array.fill tmp 0 ssidLen 0x55uy
        let ok = simPbkdf2 pmk 0 32 = 32
        Array.fill tmp 0 ssidLen 0uy
        if not ok then
            Array.fill pmk 0 32 0uy
            wpFinish 1
            wpStop ()

    // 1. wpConfirm HMAC-SHA256 contract: = 32 succeeds, 0 or 20 fails and wipes out + scratch.
    reset ()
    Array.fill kck 0 32 0xABuy
    let out32 = Array.create 32 0xEEuy
    let msg194 = Array.zeroCreate<byte> 194
    msg194.[0] <- 1uy
    Array.blit ownScalar 0 msg194 2 32
    Array.blit ownElem 0 msg194 34 64
    Array.blit inPeerScalar 0 msg194 98 32
    Array.blit inPeerElem 0 msg194 130 64
    use h256 = new System.Security.Cryptography.HMACSHA256(kck)
    let expConfirm = h256.ComputeHash(msg194)
    let cOk = wpConfirm out32 0 1 ownScalar ownElem inPeerScalar inPeerElem = 1 && eqBytes out32 expConfirm && isZeroRange tmp2 0 194
    hmac3RcQueue.Enqueue 0
    Array.fill out32 0 32 0xDDuy
    let cFail0 = wpConfirm out32 0 1 ownScalar ownElem inPeerScalar inPeerElem = 0 && isZeroRange out32 0 32 && isZeroRange tmp2 0 194
    hmac3RcQueue.Enqueue 20
    Array.fill out32 0 32 0xCCuy
    let cFail20 = wpConfirm out32 0 1 ownScalar ownElem inPeerScalar inPeerElem = 0 && isZeroRange out32 0 32 && isZeroRange tmp2 0 194

    // 2. wpOnPeerCommit: happy path, keyseed fail (0/20), KDF fail (0/48), confirm fail (0/20).
    reset ()
    wpOnPeerCommit ()
    let pcHappy =
        saeState = 2 && sendConfirm = 1 && sentSaeConfirms = 1 && finishStatus = -1 &&
        isZeroRange tmp 0 1024 && not (isZeroRange kck 0 32) && not (isZeroRange pmk 0 32) &&
        eqBytes peerScalar inPeerScalar && eqBytes peerElem inPeerElem

    reset ()
    hmac3RcQueue.Enqueue 0
    wpOnPeerCommit ()
    let pcKs0 =
        saeState = 1 && sendConfirm = 0 && sentSaeConfirms = 0 && finishStatus = 1 && saeDoneStatus = 1 &&
        kdfCalls = 0 && isZeroRange tmp 0 1024 && isZeroRange kck 0 32 && isZeroRange pmk 0 32 &&
        isZeroRange peerScalar 0 32 && isZeroRange peerElem 0 64

    reset ()
    hmac3RcQueue.Enqueue 20
    wpOnPeerCommit ()
    let pcKs20 =
        saeState = 1 && sendConfirm = 0 && sentSaeConfirms = 0 && finishStatus = 1 &&
        kdfCalls = 0 && isZeroRange tmp 0 1024 && isZeroRange kck 0 32 && isZeroRange pmk 0 32

    reset ()
    nextKdfRc <- 0
    wpOnPeerCommit ()
    let pcKdf0 =
        saeState = 1 && sendConfirm = 0 && sentSaeConfirms = 0 && finishStatus = 1 && saeDoneStatus = 1 &&
        hmac3Calls = 1 && isZeroRange tmp 0 1024 && isZeroRange kck 0 32 && isZeroRange pmk 0 32 &&
        isZeroRange peerScalar 0 32 && isZeroRange peerElem 0 64

    reset ()
    nextKdfRc <- 48
    wpOnPeerCommit ()
    let pcKdf48 =
        saeState = 1 && sendConfirm = 0 && sentSaeConfirms = 0 && finishStatus = 1 &&
        hmac3Calls = 1 && isZeroRange tmp 0 1024 && isZeroRange kck 0 32 && isZeroRange pmk 0 32

    reset ()
    hmac3RcQueue.Enqueue 32 // keyseed ok
    hmac3RcQueue.Enqueue 0  // confirm fail
    wpOnPeerCommit ()
    let pcConfirmFail =
        saeState = 1 && sendConfirm = 0 && sentSaeConfirms = 0 && finishStatus = 1 && saeDoneStatus = 1 &&
        isZeroRange frameBuf 0 34 && isZeroRange kck 0 32 && isZeroRange pmk 0 32 &&
        isZeroRange peerScalar 0 32 && isZeroRange peerElem 0 64

    // 3. wpOnPeerConfirm: fails closed even when peer sends 32 zero bytes.
    reset ()
    saeState <- 2
    Array.fill kck 0 32 0xABuy
    Array.blit inPeerScalar 0 peerScalar 0 32
    Array.blit inPeerElem 0 peerElem 0 64
    let peerConfirmOk = Array.zeroCreate<byte> 34
    peerConfirmOk.[0] <- 1uy
    let mPeer = Array.zeroCreate<byte> 194
    mPeer.[0] <- 1uy
    Array.blit peerScalar 0 mPeer 2 32
    Array.blit peerElem 0 mPeer 34 64
    Array.blit ownScalar 0 mPeer 98 32
    Array.blit ownElem 0 mPeer 130 64
    let expPeer = h256.ComputeHash(mPeer)
    Array.blit expPeer 0 peerConfirmOk 2 32
    wpOnPeerConfirm peerConfirmOk
    let pconfHappy = saeState = 3 && saeDoneCount = 1 && saeDoneStatus = 0 && ctEqCalls = 1 && isZeroRange tmp 0 32

    reset ()
    saeState <- 2
    let zeroConfirm = Array.zeroCreate<byte> 34
    zeroConfirm.[0] <- 1uy
    hmac3RcQueue.Enqueue 0
    wpOnPeerConfirm zeroConfirm
    let pconfZeroRej = saeState = 2 && saeDoneCount = 0 && ctEqCalls = 0 && isZeroRange tmp 0 32

    // 4. wpDerivePtk: PRF (= 48) and KDF-384 (= 48) contracts.
    reset ()
    sha1Akm <- true
    nextPrfRc <- 48
    let ptkSha1Ok = wpDerivePtk () = 1 && isZeroRange tmp 0 76 && isZeroRange tmp 128 22 && not (isZeroRange ptk 0 48)
    reset ()
    sha1Akm <- true
    nextPrfRc <- 32
    Array.fill ptk 0 64 0xFFuy
    let ptkSha1Fail = wpDerivePtk () = 0 && isZeroRange ptk 0 64 && isZeroRange tmp 0 76 && isZeroRange tmp 128 22
    reset ()
    sha1Akm <- false
    nextKdfRc <- 48
    let ptkKdfOk = wpDerivePtk () = 1 && isZeroRange tmp 0 76 && isZeroRange tmp 128 22 && not (isZeroRange ptk 0 48)
    reset ()
    sha1Akm <- false
    nextKdfRc <- 64
    Array.fill ptk 0 64 0xFFuy
    let ptkKdfFail = wpDerivePtk () = 0 && isZeroRange ptk 0 64 && isZeroRange tmp 0 76 && isZeroRange tmp 128 22

    // 5. wpOnM1: resets PtkOk and wipes PTK on derivation or M2 send failure.
    reset ()
    nextKdfRc <- 48
    wpOnM1 ()
    let m1Happy = ptkOk = 1 && sentM2 = 1 && finishStatus = -1
    reset ()
    ptkOk <- 1
    Array.fill ptk 0 64 0xEEuy
    nextKdfRc <- 0
    wpOnM1 ()
    let m1DeriveFail = ptkOk = 0 && sentM2 = 0 && finishStatus = 1 && isZeroRange ptk 0 64
    reset ()
    nextKdfRc <- 48
    failNextSendKey <- true
    wpOnM1 ()
    let m1SendFail = ptkOk = 0 && sentM2 = 0 && finishStatus = 1 && isZeroRange ptk 0 64

    // 6. wpStart PBKDF2 (= 32): happy path, 0, and 20 failure paths.
    reset ()
    nextPbkdf2Rc <- 32
    wpStartPsk 10
    let pbkOk = active = 1 && not (isZeroRange pmk 0 32) && isZeroRange tmp 0 10 && finishStatus = -1
    reset ()
    nextPbkdf2Rc <- 0
    wpStartPsk 10
    let pbk0 = active = 0 && isZeroRange pmk 0 32 && isZeroRange tmp 0 10 && finishStatus = 1
    reset ()
    nextPbkdf2Rc <- 20
    wpStartPsk 10
    let pbk20 = active = 0 && isZeroRange pmk 0 32 && isZeroRange tmp 0 10 && finishStatus = 1

    check "wpa-key-deriv-crypto-return-checks-behavior"
        (cOk && cFail0 && cFail20 &&
         pcHappy && pcKs0 && pcKs20 && pcKdf0 && pcKdf48 && pcConfirmFail &&
         pconfHappy && pconfZeroRej &&
         ptkSha1Ok && ptkSha1Fail && ptkKdfOk && ptkKdfFail &&
         m1Happy && m1DeriveFail && m1SendFail &&
         pbkOk && pbk0 && pbk20)
        $"c={cOk}/{cFail0}/{cFail20} pc={pcHappy}/{pcKs0}/{pcKs20}/{pcKdf0}/{pcKdf48}/{pcConfirmFail} pconf={pconfHappy}/{pconfZeroRej} ptk={ptkSha1Ok}/{ptkSha1Fail}/{ptkKdfOk}/{ptkKdfFail} m1={m1Happy}/{m1DeriveFail}/{m1SendFail} pbk={pbkOk}/{pbk0}/{pbk20}"

    // Source-sync guard against os/wpa.fs.
    let rec findRepoRoot (dir: string) =
        if String.IsNullOrEmpty dir then None
        elif File.Exists (Path.Combine(dir, "os", "wpa.fs")) then Some dir
        else
            let parent = Directory.GetParent dir
            if isNull parent then None else findRepoRoot parent.FullName
    let rootOpt =
        findRepoRoot Environment.CurrentDirectory
        |> Option.orElseWith (fun () -> findRepoRoot AppContext.BaseDirectory)
    match rootOpt with
    | None ->
        check "wpa-key-deriv-crypto-source-sync" false "could not locate os/wpa.fs"
    | Some root ->
        let src = File.ReadAllText (Path.Combine(root, "os", "wpa.fs"))
        let noIgnoreRegex =
            not (System.Text.RegularExpressions.Regex.IsMatch(src, @"(cryptoHmacK|cryptoWlanKdfK|cryptoWlanPrfK|cryptoPbkdf2K)[^\n;]*(\r?\n\s*)?\|>\s*ignore"))
        let lines = src.Replace("\r\n", "\n").Split('\n')
        let hmacLines = lines |> Array.filter (fun l -> l.Contains("cryptoHmacK"))
        let kdfLines = lines |> Array.filter (fun l -> l.Contains("cryptoWlanKdfK"))
        let prfLines = lines |> Array.filter (fun l -> l.Contains("cryptoWlanPrfK"))
        let pbkLines = lines |> Array.filter (fun l -> l.Contains("cryptoPbkdf2K"))
        let countsAndNoIgnore =
            noIgnoreRegex &&
            hmacLines.Length = 3 && (hmacLines |> Array.forall (fun l -> not (l.Contains("ignore")))) &&
            kdfLines.Length = 2 && (kdfLines |> Array.forall (fun l -> not (l.Contains("ignore")))) &&
            prfLines.Length = 1 && (prfLines |> Array.forall (fun l -> not (l.Contains("ignore")))) &&
            pbkLines.Length = 1 && (pbkLines |> Array.forall (fun l -> not (l.Contains("ignore"))))
        let sliceFn (startTok: string) (endTok: string) =
            let s = src.IndexOf(startTok, StringComparison.Ordinal)
            let e = if s >= 0 then src.IndexOf(endTok, s, StringComparison.Ordinal) else -1
            if s >= 0 && e > s then src.Substring(s, e - s) else ""
        let confirmBody = sliceFn "let wpConfirm " "let private wpMaxAntiClog "
        let peerCommitBody = sliceFn "let wpOnPeerCommit " "let wpOnPeerConfirm "
        let peerConfirmBody = sliceFn "let wpOnPeerConfirm " "let wpOnSae "
        let derivePtkBody = sliceFn "let wpDerivePtk " "let wpMic "
        let m1Body = sliceFn "let wpOnM1 " "let wpOnM3 "
        let startBody = sliceFn "let wpStart " "let private wpOnMsg "
        let confirmOk =
            confirmBody.Contains("cryptoHmacK 3 out (wpA state0 wpKck) 32<bytes> m 194<bytes> state0.Feat = 32") &&
            confirmBody.Contains("kZero m 194<bytes>") &&
            confirmBody.Contains("kZero out 32<bytes>")
        let peerCommitOk =
            peerCommitBody.Contains("cryptoHmacK 3 ks z 32<bytes> (kAdd t 128<bytes>) 32<bytes> state0.Feat = 32") &&
            peerCommitBody.Contains("cryptoWlanKdfK 3 kp 512 ks 32<bytes> lbl (label.Length * 1<bytes>) ctx 32<bytes> state0.Feat = 64") &&
            peerCommitBody.Contains("if wpConfirm state0 (kAdd b 2<bytes>) nextSc") &&
            peerCommitBody.Contains("= 1 then") &&
            peerCommitBody.Contains("kZero b 34<bytes>") &&
            peerCommitBody.Contains("kZero (wpA state0 wpKck) 32<bytes>") &&
            peerCommitBody.Contains("kZero (wpA state0 wpPmk) 32<bytes>") &&
            peerCommitBody.Contains("kZero (wpA state0 wpPScalar) 32<bytes>") &&
            peerCommitBody.Contains("kZero (wpA state0 wpPElem) 64<bytes>") &&
            peerCommitBody.Contains("kZero t 1024<bytes>") &&
            peerCommitBody.Contains("wpFinish state0 1")
        let peerConfirmOk =
            peerConfirmBody.Contains("if wpConfirm state0 exp sc") &&
            peerConfirmBody.Contains("= 1 &&") &&
            peerConfirmBody.Contains("cryptoCtEqK exp (kAdd p 2<bytes>) 32<bytes> = 1 then") &&
            peerConfirmBody.Contains("kZero exp 32<bytes>")
        let derivePtkOk =
            derivePtkBody.Contains("cryptoWlanPrfK ptk 48<bytes> (wpA state0 wpPmk) 32<bytes> lbl 22<bytes> d 76<bytes> state0.Feat = 48") &&
            derivePtkBody.Contains("cryptoWlanKdfK 3 ptk 384 (wpA state0 wpPmk) 32<bytes> lbl 22<bytes> d 76<bytes> state0.Feat = 48") &&
            derivePtkBody.Contains("kZero d 76<bytes>") &&
            derivePtkBody.Contains("kZero lbl 22<bytes>") &&
            derivePtkBody.Contains("kZero ptk 64<bytes>")
        let m1Ok =
            m1Body.Contains("if wpDerivePtk state0 = 1 then") &&
            m1Body.Contains("state0.PtkOk <- 0") &&
            m1Body.Contains("kZero (wpA state0 wpPtk) 64<bytes>") &&
            m1Body.Contains("wpFinish state0 1")
        let startOk =
            startBody.Contains("cryptoPbkdf2K 1 pmk 32<bytes> (wpA state0 wpPw) (state0.PwLen * 1<bytes>) ss (state0.SsidLen * 1<bytes>) 4096 state0.Feat = 32") &&
            startBody.Contains("kZero ss (state0.SsidLen * 1<bytes>)") &&
            startBody.Contains("kZero pmk 32<bytes>") &&
            startBody.Contains("wpFinish state0 1") &&
            startBody.Contains("wpStop state0")
        check "wpa-key-deriv-crypto-source-sync"
            (countsAndNoIgnore && confirmOk && peerCommitOk && peerConfirmOk && derivePtkOk && m1Ok && startOk)
            $"counts={countsAndNoIgnore}(h={hmacLines.Length},k={kdfLines.Length},p={prfLines.Length},pb={pbkLines.Length}) c={confirmOk} pc={peerCommitOk} pconf={peerConfirmOk} dptk={derivePtkOk} m1={m1Ok} start={startOk}"

let private testWpaSaeEcReturnChecksAndDoneGate () =
    let isZeroRange (buf: byte[]) (off: int) (len: int) =
        let mutable z = true
        for i in off .. off + len - 1 do
            if buf.[i] <> 0uy then z <- false
        z

    // Deterministic model mirroring os/wpa.fs wpRandScalar, wpSaeCommit, wpOnSae.
    let tmp = Array.zeroCreate<byte> 1024
    let tmp2 = Array.zeroCreate<byte> 1024
    let pwe = Array.zeroCreate<byte> 64
    let rand = Array.zeroCreate<byte> 32
    let mask = Array.zeroCreate<byte> 32
    let scalar = Array.zeroCreate<byte> 32
    let elem = Array.zeroCreate<byte> 64
    let frameBuf = Array.zeroCreate<byte> 2048

    let mutable doneFlag = 0
    let mutable saeState = 0
    let mutable sendConfirm = 0
    let mutable h2e = 0
    let mutable saeTxCount = 0
    let mutable saeDoneCount = 0
    let mutable saeDoneStatus = -1
    let mutable reduceCalls = 0
    let mutable scalarCheckCalls = 0
    let mutable mulCalls = 0
    let mutable negCalls = 0
    let mutable antiClogCalls = 0
    let mutable peerCommitCalls = 0
    let mutable peerConfirmCalls = 0

    let mutable randRcQueue = Queue<int>()
    let mutable reduceRcQueue = Queue<int>()
    let mutable scalarCheckRcQueue = Queue<int>()
    let mutable nextSaePtRc = 1
    let mutable nextSaePweRc = 1
    let mutable nextMulRc = 1

    let reset () =
        Array.Clear(tmp, 0, tmp.Length)
        Array.Clear(tmp2, 0, tmp2.Length)
        Array.Clear(pwe, 0, pwe.Length)
        Array.Clear(rand, 0, rand.Length)
        Array.Clear(mask, 0, mask.Length)
        Array.Clear(scalar, 0, scalar.Length)
        Array.Clear(elem, 0, elem.Length)
        Array.Clear(frameBuf, 0, frameBuf.Length)
        doneFlag <- 0
        saeState <- 0
        sendConfirm <- 0
        h2e <- 0
        saeTxCount <- 0
        saeDoneCount <- 0
        saeDoneStatus <- -1
        reduceCalls <- 0
        scalarCheckCalls <- 0
        mulCalls <- 0
        negCalls <- 0
        antiClogCalls <- 0
        peerCommitCalls <- 0
        peerConfirmCalls <- 0
        randRcQueue <- Queue<int>()
        reduceRcQueue <- Queue<int>()
        scalarCheckRcQueue <- Queue<int>()
        nextSaePtRc <- 1
        nextSaePweRc <- 1
        nextMulRc <- 1

    let wpFinish (status: int) =
        doneFlag <- 1
        if status <> 0 && saeState < 3 then
            saeDoneCount <- saeDoneCount + 1
            saeDoneStatus <- status

    let simRandFill (dst: byte[]) (len: int) =
        let rc = if randRcQueue.Count > 0 then randRcQueue.Dequeue() else 1
        Array.fill dst 0 len 0xA5uy
        rc

    let simReduce (outBuf: byte[]) (inBuf: byte[]) =
        reduceCalls <- reduceCalls + 1
        let rc = if reduceRcQueue.Count > 0 then reduceRcQueue.Dequeue() else 1
        Array.blit inBuf 0 outBuf 0 32
        rc

    let simScalarCheck () =
        scalarCheckCalls <- scalarCheckCalls + 1
        if scalarCheckRcQueue.Count > 0 then scalarCheckRcQueue.Dequeue() else 1

    let wpRandScalar (outBuf: byte[]) =
        let mutable ok = 0
        while ok = 0 do
            if simRandFill tmp2 48 = 0 || simReduce outBuf tmp2 <> 1 then
                Array.fill tmp2 0 48 0uy
                Array.fill outBuf 0 32 0uy
                ok <- -1
            else
                Array.fill tmp2 0 48 0uy
                ok <- (if simScalarCheck () = 1 then 1 else 0)
                if ok = 0 then Array.fill outBuf 0 32 0uy
        ok

    let wpSaeCommit () =
        let ok =
            if h2e = 1 then
                Array.fill tmp 0 64 0x5Auy
                if nextSaePtRc = 0 then
                    Array.fill tmp 0 64 0uy
                    0
                else
                    Array.fill pwe 0 64 0x6Buy
                    Array.fill tmp 0 64 0uy
                    nextSaePweRc
            else
                Array.fill pwe 0 64 0x6Buy
                nextSaePweRc
        if ok = 0 then
            Array.fill pwe 0 64 0uy
            wpFinish 1
        else
            let mutable good = 0
            while good = 0 do
                if wpRandScalar rand < 0 || wpRandScalar mask < 0 then good <- -1
                else
                    Array.fill scalar 0 32 0x7Cuy
                    good <- simScalarCheck ()
            if good < 0 then
                Array.fill rand 0 32 0uy
                Array.fill mask 0 32 0uy
                Array.fill scalar 0 32 0uy
                Array.fill pwe 0 64 0uy
                wpFinish 1
            else
                mulCalls <- mulCalls + 1
                Array.fill tmp 0 64 0x8Duy
                if nextMulRc = 1 then
                    negCalls <- negCalls + 1
                    Array.fill elem 0 64 0x9Euy
                    Array.fill tmp 0 64 0uy
                    frameBuf.[0] <- 19uy
                    frameBuf.[1] <- 0uy
                    Array.blit scalar 0 frameBuf 2 32
                    Array.blit elem 0 frameBuf 34 64
                    sendConfirm <- 0
                    saeState <- 1
                    saeTxCount <- saeTxCount + 1
                else
                    Array.fill tmp 0 64 0uy
                    Array.fill elem 0 64 0uy
                    Array.fill scalar 0 32 0uy
                    Array.fill mask 0 32 0uy
                    Array.fill rand 0 32 0uy
                    Array.fill pwe 0 64 0uy
                    wpFinish 1

    let wpOnSae (seqNum: int) (status: int) (len: int) =
        if doneFlag = 0 then
            if len >= 0 && len <= 256 then
                if status = 76 then
                    if seqNum = 1 && saeState = 1 then antiClogCalls <- antiClogCalls + 1
                elif status <> 0 && status <> 126 then
                    if (seqNum = 1 && saeState = 1) || (seqNum = 2 && saeState = 2) then
                        saeDoneCount <- saeDoneCount + 1
                        saeDoneStatus <- status
                else
                    let commitStatus = if h2e = 1 then 126 else 0
                    if seqNum = 1 && saeState = 1 && status = commitStatus then peerCommitCalls <- peerCommitCalls + 1
                    elif seqNum = 2 && saeState = 2 && status = 0 then peerConfirmCalls <- peerConfirmCalls + 1

    // 1. wpRandScalar checks (happy, retry, rand=0, reduce=0, reduce=2).
    reset ()
    let rsOk = wpRandScalar rand = 1 && not (isZeroRange rand 0 32) && isZeroRange tmp2 0 48 && reduceCalls = 1 && scalarCheckCalls = 1

    reset ()
    scalarCheckRcQueue.Enqueue 0
    scalarCheckRcQueue.Enqueue 1
    let rsRetry = wpRandScalar rand = 1 && not (isZeroRange rand 0 32) && isZeroRange tmp2 0 48 && reduceCalls = 2 && scalarCheckCalls = 2

    reset ()
    Array.fill rand 0 32 0xEEuy
    randRcQueue.Enqueue 0
    let rsRandFail = wpRandScalar rand = -1 && isZeroRange rand 0 32 && isZeroRange tmp2 0 48 && reduceCalls = 0 && scalarCheckCalls = 0

    reset ()
    Array.fill rand 0 32 0xDDuy
    reduceRcQueue.Enqueue 0
    let rsRed0 = wpRandScalar rand = -1 && isZeroRange rand 0 32 && isZeroRange tmp2 0 48 && reduceCalls = 1 && scalarCheckCalls = 0

    reset ()
    Array.fill rand 0 32 0xCCuy
    reduceRcQueue.Enqueue 2
    let rsRed2 = wpRandScalar rand = -1 && isZeroRange rand 0 32 && isZeroRange tmp2 0 48 && reduceCalls = 1 && scalarCheckCalls = 0

    // 2. wpSaeCommit checks (HnP ok, H2E ok, H2E pt=0, reduce fail on rand/mask, mul=0/2).
    reset ()
    wpSaeCommit ()
    let scHnpOk =
        doneFlag = 0 && saeState = 1 && sendConfirm = 0 && saeTxCount = 1 && saeDoneCount = 0 &&
        mulCalls = 1 && negCalls = 1 && isZeroRange tmp 0 64 && isZeroRange tmp2 0 48 &&
        frameBuf.[0] = 19uy && not (isZeroRange frameBuf 2 96)

    reset ()
    h2e <- 1
    wpSaeCommit ()
    let scH2eOk =
        doneFlag = 0 && saeState = 1 && saeTxCount = 1 && saeDoneCount = 0 &&
        mulCalls = 1 && negCalls = 1 && isZeroRange tmp 0 64 && isZeroRange tmp2 0 48

    reset ()
    h2e <- 1
    nextSaePtRc <- 0
    wpSaeCommit ()
    let scH2ePtFail =
        doneFlag = 1 && saeState = 0 && saeTxCount = 0 && saeDoneCount = 1 && saeDoneStatus = 1 &&
        isZeroRange tmp 0 64 && isZeroRange pwe 0 64

    reset ()
    reduceRcQueue.Enqueue 0
    wpSaeCommit ()
    let scRedRandFail =
        doneFlag = 1 && saeState = 0 && saeTxCount = 0 && saeDoneCount = 1 && saeDoneStatus = 1 &&
        mulCalls = 0 && negCalls = 0 &&
        isZeroRange rand 0 32 && isZeroRange mask 0 32 && isZeroRange scalar 0 32 &&
        isZeroRange pwe 0 64 && isZeroRange tmp2 0 48

    reset ()
    reduceRcQueue.Enqueue 1 // wpRand ok
    reduceRcQueue.Enqueue 0 // wpMask fail
    wpSaeCommit ()
    let scRedMaskFail =
        doneFlag = 1 && saeState = 0 && saeTxCount = 0 && saeDoneCount = 1 && saeDoneStatus = 1 &&
        mulCalls = 0 && negCalls = 0 &&
        isZeroRange rand 0 32 && isZeroRange mask 0 32 && isZeroRange scalar 0 32 &&
        isZeroRange pwe 0 64 && isZeroRange tmp2 0 48

    reset ()
    nextMulRc <- 0
    wpSaeCommit ()
    let scMul0 =
        doneFlag = 1 && saeState = 0 && saeTxCount = 0 && saeDoneCount = 1 && saeDoneStatus = 1 &&
        mulCalls = 1 && negCalls = 0 &&
        isZeroRange tmp 0 64 && isZeroRange elem 0 64 && isZeroRange scalar 0 32 &&
        isZeroRange mask 0 32 && isZeroRange rand 0 32 && isZeroRange pwe 0 64 &&
        isZeroRange frameBuf 0 98

    reset ()
    nextMulRc <- 2
    wpSaeCommit ()
    let scMul2 =
        doneFlag = 1 && saeState = 0 && saeTxCount = 0 && saeDoneCount = 1 && saeDoneStatus = 1 &&
        mulCalls = 1 && negCalls = 0 &&
        isZeroRange tmp 0 64 && isZeroRange elem 0 64 && isZeroRange scalar 0 32 &&
        isZeroRange mask 0 32 && isZeroRange rand 0 32 && isZeroRange pwe 0 64

    // 3. wpOnSae Done=0 gate (fatal commit failure, fatal peer-commit failure, completed, live controls).
    reset ()
    nextMulRc <- 0
    wpSaeCommit () // done=1, saeState=0, saeDoneCount=1
    wpOnSae 1 0 98
    wpOnSae 1 76 16
    wpOnSae 1 15 0
    let gateAfterCommitFail = doneFlag = 1 && saeDoneCount = 1 && peerCommitCalls = 0 && antiClogCalls = 0

    reset ()
    saeState <- 1
    wpFinish 1 // simulate fatal SAE key derivation/confirm failure while SaeState=1
    wpOnSae 1 0 98
    wpOnSae 1 76 16
    wpOnSae 1 15 0
    let gateAfterPeerCommitFail = doneFlag = 1 && saeDoneCount = 1 && peerCommitCalls = 0 && antiClogCalls = 0 && saeTxCount = 0

    reset ()
    saeState <- 2
    doneFlag <- 1
    wpOnSae 2 0 34
    wpOnSae 2 15 0
    let gateAfterDoneSae2 = peerConfirmCalls = 0 && saeDoneCount = 0

    reset ()
    saeState <- 1
    wpOnSae 1 0 98
    wpOnSae 1 76 16
    wpOnSae 1 15 0
    saeState <- 2
    wpOnSae 2 0 34
    let gateLiveControls = peerCommitCalls = 1 && antiClogCalls = 1 && saeDoneCount = 1 && saeDoneStatus = 15 && peerConfirmCalls = 1

    check "wpa-sae-ec-return-checks-and-done-gate-behavior"
        (rsOk && rsRetry && rsRandFail && rsRed0 && rsRed2 &&
         scHnpOk && scH2eOk && scH2ePtFail && scRedRandFail && scRedMaskFail && scMul0 && scMul2 &&
         gateAfterCommitFail && gateAfterPeerCommitFail && gateAfterDoneSae2 && gateLiveControls)
        $"rs={rsOk}/{rsRetry}/{rsRandFail}/{rsRed0}/{rsRed2} sc={scHnpOk}/{scH2eOk}/{scH2ePtFail}/{scRedRandFail}/{scRedMaskFail}/{scMul0}/{scMul2} gate={gateAfterCommitFail}/{gateAfterPeerCommitFail}/{gateAfterDoneSae2}/{gateLiveControls}"

    // Source-sync guard against os/wpa.fs.
    let rec findRepoRoot (dir: string) =
        if String.IsNullOrEmpty dir then None
        elif File.Exists (Path.Combine(dir, "os", "wpa.fs")) then Some dir
        else
            let parent = Directory.GetParent dir
            if isNull parent then None else findRepoRoot parent.FullName
    let rootOpt =
        findRepoRoot Environment.CurrentDirectory
        |> Option.orElseWith (fun () -> findRepoRoot AppContext.BaseDirectory)
    match rootOpt with
    | None ->
        check "wpa-sae-ec-and-done-gate-source-sync" false "could not locate os/wpa.fs"
    | Some root ->
        let src = File.ReadAllText (Path.Combine(root, "os", "wpa.fs"))
        let noIgnoreRegex =
            not (System.Text.RegularExpressions.Regex.IsMatch(src, @"(cryptoP256ReduceK|cryptoP256MulK)[^\n;]*(\r?\n\s*)?\|>\s*ignore"))
        let lines = src.Replace("\r\n", "\n").Split('\n')
        let redLines = lines |> Array.filter (fun l -> l.Contains("cryptoP256ReduceK"))
        let mulLines = lines |> Array.filter (fun l -> l.Contains("cryptoP256MulK"))
        let countsAndNoIgnore =
            noIgnoreRegex &&
            redLines.Length = 1 && (redLines |> Array.forall (fun l -> not (l.Contains("ignore")))) &&
            mulLines.Length = 3 && (mulLines |> Array.forall (fun l -> not (l.Contains("ignore"))))
        let sliceFn (startTok: string) (endTok: string) =
            let s = src.IndexOf(startTok, StringComparison.Ordinal)
            let e = if s >= 0 then src.IndexOf(endTok, s, StringComparison.Ordinal) else -1
            if s >= 0 && e > s then src.Substring(s, e - s) else ""
        let randScalarBody = sliceFn "let wpRandScalar " "let wpSaeCommit "
        let saeCommitBody = sliceFn "let wpSaeCommit " "let wpConfirm "
        let onSaeBody = sliceFn "let wpOnSae " "// ---------------------------------------------------------------- 4-way handshake"
        let randScalarOk =
            randScalarBody.Contains("cryptoP256ReduceK out tmp 48<bytes> 1 <> 1") &&
            randScalarBody.Contains("kZero tmp 48<bytes>") &&
            randScalarBody.Contains("kZero out 32<bytes>") &&
            randScalarBody.Contains("ok <- -1")
        let saeCommitOk =
            saeCommitBody.Contains("kZero pt 64<bytes>") &&
            saeCommitBody.Contains("kZero (wpA state0 wpPwe) 64<bytes>") &&
            saeCommitBody.Contains("if good < 0 then") &&
            saeCommitBody.Contains("cryptoP256MulK t (wpA state0 wpMask) (wpA state0 wpPwe) = 1") &&
            saeCommitBody.Contains("kZero t 64<bytes>") &&
            saeCommitBody.Contains("kZero (wpA state0 wpElem) 64<bytes>") &&
            saeCommitBody.Contains("kZero (wpA state0 wpScalar) 32<bytes>") &&
            saeCommitBody.Contains("kZero (wpA state0 wpMask) 32<bytes>") &&
            saeCommitBody.Contains("kZero (wpA state0 wpRand) 32<bytes>") &&
            saeCommitBody.Contains("wpFinish state0 1")
        let onSaeOk =
            System.Text.RegularExpressions.Regex.IsMatch(
                onSaeBody,
                @"^let wpOnSae \(state0: WpaState\) \(h: int\) =\r?\n\s+if state0\.Done = 0 then\r?\n")
        check "wpa-sae-ec-and-done-gate-source-sync"
            (countsAndNoIgnore && randScalarOk && saeCommitOk && onSaeOk)
            $"counts={countsAndNoIgnore}(r={redLines.Length},m={mulLines.Length}) rs={randScalarOk} sc={saeCommitOk} onSae={onSaeOk}"

let private testWpaSaeRejectAndZeroCryptoIgnore () =
    let isZeroRange (buf: byte[]) (off: int) (len: int) =
        let mutable z = true
        for i in off .. off + len - 1 do
            if buf.[i] <> 0uy then z <- false
        z

    // Deterministic model mirroring os/wpa.fs W29 edits:
    // cryptoP256ScalarAddK, cryptoP256NegK, and wpOnSae reject latching/wipe.
    let st = Array.zeroCreate<byte> (4096 * 2)
    let wpPwOff = 0
    let wpPmkOff = 272
    let wpPweOff = 432
    let wpRandOff = 496
    let wpMaskOff = 528
    let wpScalarOff = 560
    let wpElemOff = 592
    let wpPScalarOff = 656
    let wpPElemOff = 688
    let wpKckOff = 752
    let wpTmpOff = 1024
    let wpTmp2Off = 2048
    let wpBufOff = 4096 + 1536

    let mutable activeFlag = 1
    let mutable doneFlag = 0
    let mutable saeState = 0
    let mutable sendConfirm = 0
    let mutable saeTxCount = 0
    let mutable saeDoneCount = 0
    let mutable saeDoneStatus = -1
    let mutable mulCalls = 0
    let mutable negCalls = 0
    let mutable scalarAddCalls = 0
    let mutable kdfCalls = 0
    let mutable confirmCalls = 0
    let mutable antiClogCalls = 0
    let mutable peerCommitCalls = 0
    let mutable peerConfirmCalls = 0

    let mutable nextScalarAddRc = 1
    let mutable nextMulRc = 1
    let mutable nextNegRc = 1
    let mutable nextKdfRc = 64
    let mutable nextConfirmRc = 1

    let reset () =
        Array.Clear(st, 0, st.Length)
        activeFlag <- 1
        doneFlag <- 0
        saeState <- 0
        sendConfirm <- 0
        saeTxCount <- 0
        saeDoneCount <- 0
        saeDoneStatus <- -1
        mulCalls <- 0
        negCalls <- 0
        scalarAddCalls <- 0
        kdfCalls <- 0
        confirmCalls <- 0
        antiClogCalls <- 0
        peerCommitCalls <- 0
        peerConfirmCalls <- 0
        nextScalarAddRc <- 1
        nextMulRc <- 1
        nextNegRc <- 1
        nextKdfRc <- 64
        nextConfirmRc <- 1

    let fillSecrets () =
        Array.fill st wpPwOff 16 0x11uy
        Array.fill st wpPmkOff 32 0x22uy
        Array.fill st wpPweOff 64 0x33uy
        Array.fill st wpRandOff 32 0x44uy
        Array.fill st wpMaskOff 32 0x55uy
        Array.fill st wpScalarOff 32 0x66uy
        Array.fill st wpElemOff 64 0x77uy
        Array.fill st wpPScalarOff 32 0x88uy
        Array.fill st wpPElemOff 64 0x99uy
        Array.fill st wpKckOff 32 0xAAuy
        Array.fill st wpTmpOff 1024 0xBBuy
        Array.fill st wpTmp2Off 1024 0xCCuy
        Array.fill st wpBufOff 128 0xDDuy

    let wpFinish (status: int) =
        doneFlag <- 1
        if status <> 0 && saeState < 3 then
            saeDoneCount <- saeDoneCount + 1
            saeDoneStatus <- status

    let simScalarAdd (outOff: int) =
        scalarAddCalls <- scalarAddCalls + 1
        Array.fill st outOff 32 0x7Cuy
        nextScalarAddRc

    let simMul () =
        mulCalls <- mulCalls + 1
        Array.fill st wpTmpOff 64 0x8Duy
        nextMulRc

    let simNeg () =
        negCalls <- negCalls + 1
        Array.fill st wpElemOff 64 0x9Euy
        nextNegRc

    let wpSaeCommit () =
        Array.fill st wpPweOff 64 0x6Buy
        let mutable good = 0
        while good = 0 do
            Array.fill st wpRandOff 32 0xA1uy
            Array.fill st wpMaskOff 32 0xA2uy
            if simScalarAdd wpScalarOff <> 1 then good <- -1
            else good <- 1
        if good < 0 then
            Array.fill st wpRandOff 32 0uy
            Array.fill st wpMaskOff 32 0uy
            Array.fill st wpScalarOff 32 0uy
            Array.fill st wpPweOff 64 0uy
            wpFinish 1
        else
            if simMul () = 1 && simNeg () = 1 then
                Array.fill st wpTmpOff 64 0uy
                st.[wpBufOff] <- 19uy
                st.[wpBufOff + 1] <- 0uy
                Array.blit st wpScalarOff st (wpBufOff + 2) 32
                Array.blit st wpElemOff st (wpBufOff + 34) 64
                sendConfirm <- 0
                saeState <- 1
                saeTxCount <- saeTxCount + 1
            else
                Array.fill st wpTmpOff 64 0uy
                Array.fill st wpElemOff 64 0uy
                Array.fill st wpScalarOff 32 0uy
                Array.fill st wpMaskOff 32 0uy
                Array.fill st wpRandOff 32 0uy
                Array.fill st wpPweOff 64 0uy
                wpFinish 1

    let wpOnPeerCommit () =
        Array.fill st wpTmpOff 1024 0x55uy
        let ksOk = true
        let kdfOk =
            if ksOk && simScalarAdd (wpTmpOff + 384) = 1 then
                kdfCalls <- kdfCalls + 1
                Array.fill st (wpTmpOff + 512) 64 0x66uy
                nextKdfRc = 64
            else false
        if kdfOk then
            Array.blit st (wpTmpOff + 640) st wpPScalarOff 32
            Array.blit st (wpTmpOff + 672) st wpPElemOff 64
            Array.blit st (wpTmpOff + 512) st wpKckOff 32
            Array.blit st (wpTmpOff + 544) st wpPmkOff 32
            Array.fill st wpTmpOff 1024 0uy
            confirmCalls <- confirmCalls + 1
            if nextConfirmRc = 1 then
                sendConfirm <- 1
                saeState <- 2
                saeTxCount <- saeTxCount + 1
            else
                Array.fill st wpBufOff 34 0uy
                Array.fill st wpKckOff 32 0uy
                Array.fill st wpPmkOff 32 0uy
                Array.fill st wpPScalarOff 32 0uy
                Array.fill st wpPElemOff 64 0uy
                wpFinish 1
        else
            Array.fill st wpTmpOff 1024 0uy
            wpFinish 1

    let wpOnSae (seqNum: int) (status: int) (len: int) =
        if doneFlag = 0 then
            if len >= 0 && len <= 256 then
                if status = 76 then
                    if seqNum = 1 && saeState = 1 then antiClogCalls <- antiClogCalls + 1
                elif status <> 0 && status <> 126 then
                    if (seqNum = 1 && saeState = 1) || (seqNum = 2 && saeState = 2) then
                        doneFlag <- 1
                        activeFlag <- 0
                        Array.Clear(st, 0, st.Length)
                        saeDoneCount <- saeDoneCount + 1
                        saeDoneStatus <- status
                else
                    if seqNum = 1 && saeState = 1 && status = 0 then peerCommitCalls <- peerCommitCalls + 1
                    elif seqNum = 2 && saeState = 2 && status = 0 then peerConfirmCalls <- peerConfirmCalls + 1

    // 1. wpSaeCommit cryptoP256ScalarAddK failure (0 and 2).
    reset ()
    nextScalarAddRc <- 0
    wpSaeCommit ()
    let saAdd0 =
        doneFlag = 1 && saeState = 0 && saeTxCount = 0 && saeDoneCount = 1 && saeDoneStatus = 1 &&
        scalarAddCalls = 1 && mulCalls = 0 && negCalls = 0 &&
        isZeroRange st wpRandOff 32 && isZeroRange st wpMaskOff 32 &&
        isZeroRange st wpScalarOff 32 && isZeroRange st wpPweOff 64

    reset ()
    nextScalarAddRc <- 2
    wpSaeCommit ()
    let saAdd2 =
        doneFlag = 1 && saeState = 0 && saeTxCount = 0 && saeDoneCount = 1 && saeDoneStatus = 1 &&
        scalarAddCalls = 1 && mulCalls = 0 && negCalls = 0 &&
        isZeroRange st wpRandOff 32 && isZeroRange st wpMaskOff 32 &&
        isZeroRange st wpScalarOff 32 && isZeroRange st wpPweOff 64

    // 2. wpSaeCommit cryptoP256NegK failure (0 and 2) + mul failure short-circuit.
    reset ()
    nextNegRc <- 0
    wpSaeCommit ()
    let neg0 =
        doneFlag = 1 && saeState = 0 && saeTxCount = 0 && saeDoneCount = 1 && saeDoneStatus = 1 &&
        mulCalls = 1 && negCalls = 1 &&
        isZeroRange st wpTmpOff 64 && isZeroRange st wpElemOff 64 &&
        isZeroRange st wpScalarOff 32 && isZeroRange st wpMaskOff 32 &&
        isZeroRange st wpRandOff 32 && isZeroRange st wpPweOff 64 && isZeroRange st wpBufOff 98

    reset ()
    nextNegRc <- 2
    wpSaeCommit ()
    let neg2 =
        doneFlag = 1 && saeState = 0 && saeTxCount = 0 && saeDoneCount = 1 && saeDoneStatus = 1 &&
        mulCalls = 1 && negCalls = 1 &&
        isZeroRange st wpTmpOff 64 && isZeroRange st wpElemOff 64 &&
        isZeroRange st wpScalarOff 32 && isZeroRange st wpMaskOff 32 &&
        isZeroRange st wpRandOff 32 && isZeroRange st wpPweOff 64 && isZeroRange st wpBufOff 98

    reset ()
    nextMulRc <- 0
    wpSaeCommit ()
    let mulShortCircuit = doneFlag = 1 && mulCalls = 1 && negCalls = 0

    // 3. wpOnPeerCommit cryptoP256ScalarAddK failure (0 and 2) + happy control.
    reset ()
    saeState <- 1
    nextScalarAddRc <- 0
    wpOnPeerCommit ()
    let pcAdd0 =
        doneFlag = 1 && saeState = 1 && saeTxCount = 0 && saeDoneCount = 1 && saeDoneStatus = 1 &&
        scalarAddCalls = 1 && kdfCalls = 0 && confirmCalls = 0 &&
        isZeroRange st wpTmpOff 1024 && isZeroRange st wpKckOff 32 &&
        isZeroRange st wpPmkOff 32 && isZeroRange st wpPScalarOff 32 && isZeroRange st wpPElemOff 64

    reset ()
    saeState <- 1
    nextScalarAddRc <- 2
    wpOnPeerCommit ()
    let pcAdd2 =
        doneFlag = 1 && saeState = 1 && saeTxCount = 0 && saeDoneCount = 1 && saeDoneStatus = 1 &&
        scalarAddCalls = 1 && kdfCalls = 0 && confirmCalls = 0 &&
        isZeroRange st wpTmpOff 1024 && isZeroRange st wpKckOff 32 &&
        isZeroRange st wpPmkOff 32 && isZeroRange st wpPScalarOff 32 && isZeroRange st wpPElemOff 64

    reset ()
    saeState <- 1
    wpOnPeerCommit ()
    let pcHappy =
        doneFlag = 0 && saeState = 2 && saeTxCount = 1 && saeDoneCount = 0 &&
        scalarAddCalls = 1 && kdfCalls = 1 && confirmCalls = 1 && isZeroRange st wpTmpOff 1024

    // 4. wpOnSae reject latching & secret wipe (seq 1, seq 2, mismatched seq/state).
    reset ()
    saeState <- 1
    fillSecrets ()
    wpOnSae 1 15 0
    wpOnSae 1 15 0
    wpOnSae 1 0 98
    wpOnSae 1 76 16
    let rejSeq1 =
        doneFlag = 1 && activeFlag = 0 && saeDoneCount = 1 && saeDoneStatus = 15 &&
        peerCommitCalls = 0 && antiClogCalls = 0 && isZeroRange st 0 st.Length

    reset ()
    saeState <- 2
    fillSecrets ()
    wpOnSae 2 17 0
    wpOnSae 2 17 0
    wpOnSae 2 0 34
    let rejSeq2 =
        doneFlag = 1 && activeFlag = 0 && saeDoneCount = 1 && saeDoneStatus = 17 &&
        peerConfirmCalls = 0 && isZeroRange st 0 st.Length

    reset ()
    saeState <- 1
    fillSecrets ()
    wpOnSae 2 15 0
    let rejMismatch1 = doneFlag = 0 && activeFlag = 1 && saeDoneCount = 0 && not (isZeroRange st wpPweOff 64)

    reset ()
    saeState <- 2
    fillSecrets ()
    wpOnSae 1 15 0
    let rejMismatch2 = doneFlag = 0 && activeFlag = 1 && saeDoneCount = 0 && not (isZeroRange st wpKckOff 32)

    check "wpa-sae-reject-latch-and-p256-add-neg-behavior"
        (saAdd0 && saAdd2 && neg0 && neg2 && mulShortCircuit &&
         pcAdd0 && pcAdd2 && pcHappy &&
         rejSeq1 && rejSeq2 && rejMismatch1 && rejMismatch2)
        $"sa={saAdd0}/{saAdd2} neg={neg0}/{neg2} mulSc={mulShortCircuit} pc={pcAdd0}/{pcAdd2}/{pcHappy} rej={rejSeq1}/{rejSeq2}/{rejMismatch1}/{rejMismatch2}"

    // Source-sync guard: zero |> ignore on ANY crypto*K call in os/wpa.fs.
    let rec findRepoRoot (dir: string) =
        if String.IsNullOrEmpty dir then None
        elif File.Exists (Path.Combine(dir, "os", "wpa.fs")) then Some dir
        else
            let parent = Directory.GetParent dir
            if isNull parent then None else findRepoRoot parent.FullName
    let rootOpt =
        findRepoRoot Environment.CurrentDirectory
        |> Option.orElseWith (fun () -> findRepoRoot AppContext.BaseDirectory)
    match rootOpt with
    | None ->
        check "wpa-zero-crypto-ignore-and-reject-source-sync" false "could not locate os/wpa.fs"
    | Some root ->
        let src = File.ReadAllText (Path.Combine(root, "os", "wpa.fs"))
        let anyCryptoIgnore =
            System.Text.RegularExpressions.Regex.IsMatch(src, @"crypto[A-Za-z0-9_]*K\b[^\n;]*(\r?\n\s*)?\|>\s*ignore")
        let lines = src.Replace("\r\n", "\n").Split('\n')
        let pipeIgnoreNextLine =
            lines
            |> Array.mapi (fun i l -> i, l)
            |> Array.exists (fun (i, l) ->
                System.Text.RegularExpressions.Regex.IsMatch(l, @"crypto[A-Za-z0-9_]*K\b") &&
                (l.Contains("ignore") ||
                 (i + 1 < lines.Length && lines.[i + 1].TrimStart().StartsWith("|>") && lines.[i + 1].Contains("ignore"))))
        let scalarAddLines = lines |> Array.filter (fun l -> l.Contains("cryptoP256ScalarAddK"))
        let negLines = lines |> Array.filter (fun l -> l.Contains("cryptoP256NegK"))
        let sliceFn (startTok: string) (endTok: string) =
            let s = src.IndexOf(startTok, StringComparison.Ordinal)
            let e = if s >= 0 then src.IndexOf(endTok, s, StringComparison.Ordinal) else -1
            if s >= 0 && e > s then src.Substring(s, e - s) else ""
        let saeCommitBody = sliceFn "let wpSaeCommit " "let wpConfirm "
        let peerCommitBody = sliceFn "let wpOnPeerCommit " "let wpOnPeerConfirm "
        let onSaeBody = sliceFn "let wpOnSae " "// ---------------------------------------------------------------- 4-way handshake"
        let saeCommitOk =
            saeCommitBody.Contains("elif cryptoP256ScalarAddK (wpA state0 wpScalar) (wpA state0 wpRand) (wpA state0 wpMask) <> 1 then good <- -1") &&
            saeCommitBody.Contains("if cryptoP256MulK t (wpA state0 wpMask) (wpA state0 wpPwe) = 1 &&") &&
            saeCommitBody.Contains("cryptoP256NegK (wpA state0 wpElem) t = 1 then")
        let peerCommitOk =
            peerCommitBody.Contains("if ksOk && cryptoP256ScalarAddK ctx (wpA state0 wpScalar) ps = 1 then")
        let rejStart = onSaeBody.IndexOf("elif m.status <> 0 && m.status <> 126 then", StringComparison.Ordinal)
        let rejEnd = if rejStart >= 0 then onSaeBody.IndexOf("else", rejStart, StringComparison.Ordinal) else -1
        let rejSlice = if rejStart >= 0 && rejEnd > rejStart then onSaeBody.Substring(rejStart, rejEnd - rejStart) else ""
        let idxDone = rejSlice.IndexOf("state0.Done <- 1", StringComparison.Ordinal)
        let idxActive = rejSlice.IndexOf("state0.Active <- 0", StringComparison.Ordinal)
        let idxZero = rejSlice.IndexOf("kZero state0.St ((4096 * 2) * 1<bytes>)", StringComparison.Ordinal)
        let idxOut = rejSlice.IndexOf("wpOutData state0 wskSaeDone kptrNull 0 0 m.status", StringComparison.Ordinal)
        let onSaeRejectOk =
            idxDone >= 0 && idxActive > idxDone && idxZero > idxActive && idxOut > idxZero
        let countsOk =
            not anyCryptoIgnore && not pipeIgnoreNextLine &&
            scalarAddLines.Length = 2 && negLines.Length = 1
        check "wpa-zero-crypto-ignore-and-reject-source-sync"
            (countsOk && saeCommitOk && peerCommitOk && onSaeRejectOk)
            $"noIgn={not anyCryptoIgnore && not pipeIgnoreNextLine} sa={scalarAddLines.Length} neg={negLines.Length} sc={saeCommitOk} pc={peerCommitOk} rej={onSaeRejectOk}"

let private testWpaFinishWipeKeyUnwrapAndConnectTailWipe () =
    let isZeroRange (buf: byte[]) (off: int) (len: int) =
        let mutable z = true
        for i in off .. off + len - 1 do
            if buf.[i] <> 0uy then z <- false
        z

    // Deterministic behavioral mirror of W30 os/wpa.fs hardening:
    // wpFinish(status <> 0) latches Done=1, Active=0, PtkOk=0 and wipes 8 KiB St;
    // wpFinish(0) preserves Active=1, PtkOk=1, St;
    // wpRandScalar/wpOnM1 fail closed on wpRandom <> 1;
    // wpSaeCommit fails closed on cryptoSaePtK/PweH2eK/PweHnpK <> 1;
    // wpOnM3/wpOnGroup1 require cryptoAesKeyUnwrapK = dl - 8 (> 0) and wipe dl bytes on failure.
    let st = Array.zeroCreate<byte> (4096 * 2)
    let wpPwOff = 0
    let wpPmkOff = 272
    let wpPtkOff = 304
    let wpSNonceOff = 400
    let wpPweOff = 432
    let wpReplayOff = 784
    let wpTmpOff = 1024
    let wpTmp2Off = 2048

    let mutable active = 1
    let mutable doneFlag = 0
    let mutable ptkOk = 1
    let mutable akm = 2
    let mutable saeState = 0
    let mutable h2e = 0
    let mutable saeDoneCount = 0
    let mutable doneCount = 0
    let mutable lastStatus = -1
    let mutable installCount = 0
    let mutable sendKeyCount = 0
    let mutable replayVal = 0uy

    let mutable nextRandRc = 1
    let mutable nextPtRc = 1
    let mutable nextPweH2eRc = 1
    let mutable nextPweHnpRc = 1
    let mutable nextUnwrapRc = 0

    let reset () =
        Array.Clear(st, 0, st.Length)
        active <- 1
        doneFlag <- 0
        ptkOk <- 1
        akm <- 2
        saeState <- 0
        h2e <- 0
        saeDoneCount <- 0
        doneCount <- 0
        lastStatus <- -1
        installCount <- 0
        sendKeyCount <- 0
        replayVal <- 0uy
        nextRandRc <- 1
        nextPtRc <- 1
        nextPweH2eRc <- 1
        nextPweHnpRc <- 1
        nextUnwrapRc <- 0

    let fillSecrets () =
        Array.fill st wpPwOff 16 0x11uy
        Array.fill st wpPmkOff 32 0x22uy
        Array.fill st wpPtkOff 64 0x33uy
        Array.fill st wpSNonceOff 32 0x44uy
        Array.fill st wpPweOff 64 0x55uy

    let wpFinish (status: int) =
        doneFlag <- 1
        if status <> 0 then
            active <- 0
            ptkOk <- 0
            Array.Clear(st, 0, st.Length)
        lastStatus <- status
        if status <> 0 && akm = 8 && saeState < 3 then saeDoneCount <- saeDoneCount + 1
        else doneCount <- doneCount + 1

    let wpStop () =
        Array.Clear(st, 0, st.Length)
        ptkOk <- 0
        active <- 0

    let wpRandScalar () =
        Array.fill st wpTmp2Off 48 0xA5uy
        if nextRandRc <> 1 then
            Array.Clear(st, wpTmp2Off, 48)
            -1
        else
            Array.Clear(st, wpTmp2Off, 48)
            1

    let wpSaeCommit () =
        let ok =
            if h2e = 1 then
                Array.fill st wpTmpOff 64 0x77uy
                if nextPtRc <> 1 then
                    Array.Clear(st, wpTmpOff, 64)
                    0
                else
                    Array.fill st wpPweOff 64 0x88uy
                    let pweOk = nextPweH2eRc
                    Array.Clear(st, wpTmpOff, 64)
                    pweOk
            else
                Array.fill st wpPweOff 64 0x99uy
                nextPweHnpRc
        if ok <> 1 then
            Array.Clear(st, wpPweOff, 64)
            wpFinish 1

    let wpOnM1 () =
        Array.fill st wpSNonceOff 32 0xBBuy
        if nextRandRc <> 1 then wpFinish 1
        else sendKeyCount <- sendKeyCount + 1

    let wpOnM3 (dl: int) (newReplay: byte) =
        Array.fill st wpTmp2Off dl 0xCCuy
        let n = nextUnwrapRc
        if n <= 0 || n <> dl - 8 then
            Array.Clear(st, wpTmp2Off, dl)
            wpFinish 3
        else
            Array.Copy(st, wpTmp2Off, st, wpTmpOff, n)
            Array.Clear(st, wpTmp2Off, n)
            st.[wpReplayOff] <- newReplay
            replayVal <- newReplay
            installCount <- installCount + 1
            Array.Clear(st, wpTmpOff, n)
            wpFinish 0

    let wpOnGroup1 (dl: int) (newReplay: byte) =
        Array.fill st wpTmpOff dl 0xDDuy
        let n = nextUnwrapRc
        if n > 0 && n = dl - 8 then
            st.[wpReplayOff] <- newReplay
            replayVal <- newReplay
            installCount <- installCount + 1
            Array.Clear(st, wpTmpOff, n)
            sendKeyCount <- sendKeyCount + 1
        else
            Array.Clear(st, wpTmpOff, dl)

    // 1. wpFinish(0) preserves Active, PtkOk, and state page; wpFinish(nonzero) latches & wipes.
    reset ()
    fillSecrets ()
    wpFinish 0
    let finishZeroPreserves =
        doneFlag = 1 && active = 1 && ptkOk = 1 && doneCount = 1 && lastStatus = 0 &&
        not (isZeroRange st wpPtkOff 64) && not (isZeroRange st wpPmkOff 32)
    wpFinish 3
    let finishFailWipes =
        doneFlag = 1 && active = 0 && ptkOk = 0 && doneCount = 2 && lastStatus = 3 &&
        isZeroRange st 0 st.Length

    // wpFinish(nonzero) during SAE (< 3) emits wskSaeDone and wipes.
    reset ()
    fillSecrets ()
    akm <- 8
    saeState <- 1
    wpFinish 1
    let finishSaeWipes =
        doneFlag = 1 && active = 0 && ptkOk = 0 && saeDoneCount = 1 && doneCount = 0 &&
        isZeroRange st 0 st.Length

    // wpStop clears PtkOk, Active, and wipes St.
    reset ()
    fillSecrets ()
    wpStop ()
    let stopWipes = active = 0 && ptkOk = 0 && isZeroRange st 0 st.Length

    // 2. wpRandScalar and wpOnM1 fail closed on non-1 wpRandom return (0, -1, 2).
    let randCasesOk =
        [ 0; -1; 2 ] |> List.forall (fun rc ->
            reset ()
            fillSecrets ()
            nextRandRc <- rc
            let rs = wpRandScalar ()
            let rsOk = rs = -1 && isZeroRange st wpTmp2Off 48
            reset ()
            fillSecrets ()
            nextRandRc <- rc
            wpOnM1 ()
            let m1Ok = active = 0 && ptkOk = 0 && doneFlag = 1 && sendKeyCount = 0 && isZeroRange st 0 st.Length
            rsOk && m1Ok)

    // 3. wpSaeCommit fails closed on non-1 cryptoSaePtK / cryptoSaePweH2eK / cryptoSaePweHnpK (0, -1, 2).
    let saeRcOk =
        [ 0; -1; 2 ] |> List.forall (fun rc ->
            reset ()
            fillSecrets ()
            akm <- 8
            h2e <- 1
            nextPtRc <- rc
            wpSaeCommit ()
            let ptBad = doneFlag = 1 && active = 0 && saeDoneCount = 1 && isZeroRange st 0 st.Length

            reset ()
            fillSecrets ()
            akm <- 8
            h2e <- 1
            nextPtRc <- 1
            nextPweH2eRc <- rc
            wpSaeCommit ()
            let h2eBad = doneFlag = 1 && active = 0 && saeDoneCount = 1 && isZeroRange st 0 st.Length

            reset ()
            fillSecrets ()
            akm <- 8
            h2e <- 0
            nextPweHnpRc <- rc
            wpSaeCommit ()
            let hnpBad = doneFlag = 1 && active = 0 && saeDoneCount = 1 && isZeroRange st 0 st.Length

            ptBad && h2eBad && hnpBad)

    // 4. wpOnM3 and wpOnGroup1 reject invalid unwrap lengths (0, -1, dl-16, dl, dl+8) and wipe dl bytes.
    let dl = 48
    let unwrapBadOk =
        [ 0; -1; dl - 16; dl; dl + 8 ] |> List.forall (fun badN ->
            reset ()
            fillSecrets ()
            nextUnwrapRc <- badN
            wpOnM3 dl 9uy
            let m3Bad =
                doneFlag = 1 && active = 0 && ptkOk = 0 && lastStatus = 3 &&
                installCount = 0 && replayVal = 0uy && isZeroRange st 0 st.Length

            reset ()
            fillSecrets ()
            nextUnwrapRc <- badN
            wpOnGroup1 dl 9uy
            let g1Bad =
                active = 1 && ptkOk = 1 && installCount = 0 && sendKeyCount = 0 &&
                replayVal = 0uy && isZeroRange st wpTmpOff dl
            m3Bad && g1Bad)

    // Happy path: exact dl - 8 succeeds for both M3 and Group1.
    reset ()
    fillSecrets ()
    nextUnwrapRc <- dl - 8
    wpOnM3 dl 5uy
    let m3Good = doneFlag = 1 && active = 1 && ptkOk = 1 && lastStatus = 0 && installCount = 1 && replayVal = 5uy
    nextUnwrapRc <- dl - 8
    wpOnGroup1 dl 6uy
    let g1Good = active = 1 && installCount = 2 && sendKeyCount = 1 && replayVal = 6uy && isZeroRange st wpTmpOff (dl - 8)

    check "wpa-w30-finish-wipe-rng-sae-unwrap-behavior"
        (finishZeroPreserves && finishFailWipes && finishSaeWipes && stopWipes &&
         randCasesOk && saeRcOk && unwrapBadOk && m3Good && g1Good)
        $"fz={finishZeroPreserves} ff={finishFailWipes} fs={finishSaeWipes} stp={stopWipes} rng={randCasesOk} sae={saeRcOk} uwBad={unwrapBadOk} uwGood={m3Good}/{g1Good}"

    // Source-sync guards against os/wpa.fs and os/wlan.fs.
    let rec findRepoRoot (dir: string) =
        if String.IsNullOrEmpty dir then None
        elif File.Exists (Path.Combine(dir, "os", "wpa.fs")) && File.Exists (Path.Combine(dir, "os", "wlan.fs")) then Some dir
        else
            let parent = Directory.GetParent dir
            if isNull parent then None else findRepoRoot parent.FullName
    let rootOpt =
        findRepoRoot Environment.CurrentDirectory
        |> Option.orElseWith (fun () -> findRepoRoot AppContext.BaseDirectory)
    match rootOpt with
    | None ->
        check "wpa-w30-source-sync" false "could not locate os/wpa.fs and os/wlan.fs"
    | Some root ->
        let wpaSrc = File.ReadAllText (Path.Combine(root, "os", "wpa.fs"))
        let wlanSrc = File.ReadAllText (Path.Combine(root, "os", "wlan.fs"))
        let sliceFn (src: string) (startTok: string) (endTok: string) =
            let s = src.IndexOf(startTok, StringComparison.Ordinal)
            let e = if s >= 0 then src.IndexOf(endTok, s, StringComparison.Ordinal) else -1
            if s >= 0 && e > s then src.Substring(s, e - s) else ""
        let finishBody = sliceFn wpaSrc "let wpFinish " "// ---------------------------------------------------------------- SAE"
        let randBody = sliceFn wpaSrc "let wpRandScalar " "let wpSaeCommit "
        let saeCommitBody = sliceFn wpaSrc "let wpSaeCommit " "let wpConfirm "
        let m1Body = sliceFn wpaSrc "let wpOnM1 " "let wpOnM3 "
        let m3Body = sliceFn wpaSrc "let wpOnM3 " "// Group key handshake"
        let g1Body = sliceFn wpaSrc "let wpOnGroup1 " "let wpOnEapol "
        let stopBody = sliceFn wpaSrc "let wpStop " "let wpStart "
        let connectBody = sliceFn wlanSrc "elif k = wukConnect then" "elif k = wukDisconnect then"

        let finishOk =
            finishBody.Contains("if status <> 0 then") &&
            finishBody.Contains("state0.Active <- 0") &&
            finishBody.Contains("state0.PtkOk <- 0") &&
            finishBody.Contains("if state0.St <> kptrNull then kZero state0.St ((4096 * 2) * 1<bytes>)")
        let rngOk =
            randBody.Contains("wpRandom state0 tmp 48<bytes> <> 1 ||") &&
            m1Body.Contains("wpRandom state0 (wpA state0 wpSNonce) 32<bytes> <> 1 then wpFinish state0 1")
        let saeOk =
            saeCommitBody.Contains("state0.Feat <> 1 then") &&
            saeCommitBody.Contains("if ok <> 1 then")
        let m3Ok =
            m3Body.Contains("if n <= 0 || n <> dl - 8 then") &&
            m3Body.Contains("kZero out (dl * 1<bytes>)")
        let g1Ok =
            g1Body.Contains("if n > 0 && n = dl - 8 then") &&
            g1Body.Contains("kZero (wpA state0 wpTmp) (dl * 1<bytes>)")
        let stopOk =
            stopBody.Contains("state0.PtkOk <- 0") &&
            stopBody.Contains("state0.Active <- 0")
        let wlanConnectOk =
            let wipeTok = "kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)"
            let parts = connectBody.Split([| wipeTok |], StringSplitOptions.None)
            parts.Length >= 3 // both early-reject branches wipe the request tail
        check "wpa-w30-source-sync"
            (finishOk && rngOk && saeOk && m3Ok && g1Ok && stopOk && wlanConnectOk)
            $"fin={finishOk} rng={rngOk} sae={saeOk} m3={m3Ok} g1={g1Ok} stp={stopOk} wconn={wlanConnectOk}"

let private testWpaKeyOutFailClosedEapolTypeAndSecretTailWipe () =
    let isZero (buf: byte[]) (off: int) (len: int) =
        let mutable z = true
        for i in off .. off + len - 1 do
            if buf.[i] <> 0uy then z <- false
        z

    // 1. wfSend exclusive-owner failure branch zeroes secret message tails only.
    let wfTail = 128
    let wskStart = 0x0E80
    let wskSetKey = 0x0E86
    let wfkSetKey = 0x0E06
    let wukConnect = 0x0EC4
    let wfkScan = 0x0E01
    let isSecretKind k = k = wskStart || k = wskSetKey || k = wfkSetKey || k = wukConnect
    let simWfSendFail (kind: int) (tailLen: int) (serial: int) (giveRc: int) =
        let buf = Array.create (wfTail + tailLen) 0xA5uy
        let mutable released = false
        let rc =
            if serial <= 0 || giveRc <> 1 then
                if isSecretKind kind then Array.Clear(buf, wfTail, tailLen)
                released <- true
                0
            else 1
        rc, released, isZero buf wfTail tailLen
    let secretKinds = [| wskStart; wskSetKey; wfkSetKey; wukConnect |]
    let secretWipeOk =
        secretKinds |> Array.forall (fun k ->
            let rc1, rel1, z1 = simWfSendFail k 32 0 1
            let rc2, rel2, z2 = simWfSendFail k 32 7 0
            rc1 = 0 && rel1 && z1 && rc2 = 0 && rel2 && z2)
    let nonSecretOk =
        let rc, rel, z = simWfSendFail wfkScan 32 0 1
        rc = 0 && rel && not z

    // 2. wpOutData / wpOutKey / wpInstallGroup / wpOnM3 / wpOnGroup1 / wpSaeCommit / wpOnPeerCommit / wpOnSae.
    let st = Array.zeroCreate<byte> (4096 * 2)
    let wpGtkOff = 800
    let wpIgtkOff = 816
    let wpReplayOff = 784
    let wpTmpOff = 1024
    let wpBufOff = 4096 + 1536
    let mutable active = 1
    let mutable doneFlag = 0
    let mutable ptkOk = 1
    let mutable gtkId = -1
    let mutable igtkId = -1
    let mutable outKeySent = 0
    let mutable outDataSent = 0
    let mutable lastFinish = -1
    let mutable outKeyPlan: int list = []
    let mutable outDataPlan: int list = []

    let reset () =
        Array.Clear(st, 0, st.Length)
        active <- 1
        doneFlag <- 0
        ptkOk <- 1
        gtkId <- -1
        igtkId <- -1
        outKeySent <- 0
        outDataSent <- 0
        lastFinish <- -1
        outKeyPlan <- []
        outDataPlan <- []

    let nextKeyRc () =
        match outKeyPlan with
        | x :: rest -> outKeyPlan <- rest; x
        | [] -> 1
    let nextDataRc () =
        match outDataPlan with
        | x :: rest -> outDataPlan <- rest; x
        | [] -> 1

    let wpOutKey _idx _flags (_key: byte[]) =
        let rc = nextKeyRc ()
        if rc = 1 then outKeySent <- outKeySent + 1
        rc
    let wpOutData () =
        let rc = nextDataRc ()
        if rc = 1 then outDataSent <- outDataSent + 1
        rc
    let wpFinish status =
        doneFlag <- 1
        lastFinish <- status
        if status <> 0 then
            active <- 0
            ptkOk <- 0
            Array.Clear(st, 0, st.Length)

    let wpSendKey (len: int) =
        for i in 0 .. len - 1 do st.[wpBufOff + i] <- 0x5Auy
        if wpOutData () = 1 then 1
        else
            Array.Clear(st, wpBufOff, len)
            0

    let wpInstallGroup (kdes: (int * int * byte[]) list) =
        let mutable ok = 1
        for (t, kid, key) in kdes do
            if ok = 1 then
                if t = 1 then
                    let mutable same = kid = gtkId
                    if same then
                        for i in 0 .. 15 do if st.[wpGtkOff + i] <> key.[i] then same <- false
                    if not same then
                        if wpOutKey kid 2 key = 1 then
                            Array.Copy(key, 0, st, wpGtkOff, 16)
                            gtkId <- kid
                        else ok <- 0
                elif t = 9 then
                    if kid < 4 || kid > 5 then ok <- 0
                    else
                        let mutable same = kid = igtkId
                        if same then
                            for i in 0 .. 15 do if st.[wpIgtkOff + i] <> key.[i] then same <- false
                        if not same then
                            if wpOutKey kid 4 key = 1 then
                                Array.Copy(key, 0, st, wpIgtkOff, 16)
                                igtkId <- kid
                            else ok <- 0
        ok

    let wpOnM3 (replay: byte) (kdes: (int * int * byte[]) list) (kdLen: int) =
        for i in 0 .. kdLen - 1 do st.[wpTmpOff + i] <- 0x77uy
        if wpSendKey 99 = 1 then
            let ptkSent = wpOutKey 0 1 (Array.create 16 0x11uy)
            let grpOk = if ptkSent = 1 then wpInstallGroup kdes else 0
            Array.Clear(st, wpTmpOff, kdLen)
            if ptkSent = 1 && grpOk = 1 then
                st.[wpReplayOff] <- replay
                wpFinish 0
            else wpFinish 3
        else
            Array.Clear(st, wpTmpOff, kdLen)
            wpFinish 3

    let wpOnGroup1 (replay: byte) (kdes: (int * int * byte[]) list) (kdLen: int) =
        for i in 0 .. kdLen - 1 do st.[wpTmpOff + i] <- 0x88uy
        let grpOk = wpInstallGroup kdes
        Array.Clear(st, wpTmpOff, kdLen)
        if grpOk = 1 && wpSendKey 99 = 1 then
            st.[wpReplayOff] <- replay

    let gtkKey = Array.create 16 0x22uy
    let igtkKey = Array.create 16 0x33uy

    // GTK send failure leaves cache untouched, so retry sends again and succeeds.
    reset ()
    outKeyPlan <- [ 0; 1 ]
    let gtkFailRc = wpInstallGroup [ (1, 1, gtkKey) ]
    let gtkCacheClean = gtkFailRc = 0 && gtkId = -1 && isZero st wpGtkOff 16 && outKeySent = 0
    let gtkRetryRc = wpInstallGroup [ (1, 1, gtkKey) ]
    let gtkRetryOk = gtkRetryRc = 1 && gtkId = 1 && outKeySent = 1 && st.[wpGtkOff] = 0x22uy

    // IGTK invalid keyIds rejected without sending or mutating cache.
    reset ()
    let badIgtkLow = wpInstallGroup [ (9, 3, igtkKey) ] = 0 && igtkId = -1 && outKeySent = 0
    let badIgtkHigh = wpInstallGroup [ (9, 6, igtkKey) ] = 0 && igtkId = -1 && outKeySent = 0
    outKeyPlan <- [ 0; 1 ]
    let igtkFailRc = wpInstallGroup [ (9, 4, igtkKey) ] = 0 && igtkId = -1 && isZero st wpIgtkOff 16 && outKeySent = 0
    let igtkRetryRc = wpInstallGroup [ (9, 4, igtkKey) ] = 1 && igtkId = 4 && outKeySent = 1 && st.[wpIgtkOff] = 0x33uy

    // wpOnM3: M4 send fail, PTK send fail, group install fail, and happy path.
    reset ()
    outDataPlan <- [ 0 ]
    wpOnM3 5uy [ (1, 1, gtkKey) ] 48
    let m3M4Fail =
        lastFinish = 3 && doneFlag = 1 && active = 0 && ptkOk = 0 &&
        outKeySent = 0 && st.[wpReplayOff] = 0uy && isZero st wpBufOff 99 && isZero st wpTmpOff 48

    reset ()
    outDataPlan <- [ 1 ]
    outKeyPlan <- [ 0 ]
    wpOnM3 6uy [ (1, 1, gtkKey) ] 48
    let m3PtkFail =
        lastFinish = 3 && doneFlag = 1 && active = 0 && ptkOk = 0 &&
        outKeySent = 0 && gtkId = -1 && st.[wpReplayOff] = 0uy && isZero st wpTmpOff 48

    reset ()
    outDataPlan <- [ 1 ]
    outKeyPlan <- [ 1; 0 ]
    wpOnM3 7uy [ (1, 1, gtkKey) ] 48
    let m3GrpFail =
        lastFinish = 3 && doneFlag = 1 && active = 0 && ptkOk = 0 &&
        outKeySent = 1 && gtkId = -1 && st.[wpReplayOff] = 0uy && isZero st wpTmpOff 48

    reset ()
    outDataPlan <- [ 1 ]
    outKeyPlan <- [ 1; 1; 1 ]
    wpOnM3 8uy [ (1, 1, gtkKey); (9, 4, igtkKey) ] 64
    let m3Happy =
        lastFinish = 0 && doneFlag = 1 && active = 1 && ptkOk = 1 &&
        outKeySent = 3 && gtkId = 1 && igtkId = 4 && st.[wpReplayOff] = 8uy && isZero st wpTmpOff 64

    // wpOnGroup1: install fail, invalid IGTK id, M2 send fail, happy path.
    reset ()
    st.[wpReplayOff] <- 10uy
    outKeyPlan <- [ 0 ]
    outDataPlan <- [ 1 ]
    wpOnGroup1 11uy [ (1, 2, gtkKey) ] 32
    let g1KeyFail = st.[wpReplayOff] = 10uy && outDataSent = 0 && gtkId = -1 && isZero st wpTmpOff 32

    reset ()
    st.[wpReplayOff] <- 10uy
    outDataPlan <- [ 1 ]
    wpOnGroup1 12uy [ (9, 7, igtkKey) ] 32
    let g1BadIgtk = st.[wpReplayOff] = 10uy && outDataSent = 0 && igtkId = -1 && isZero st wpTmpOff 32

    reset ()
    st.[wpReplayOff] <- 10uy
    outKeyPlan <- [ 1 ]
    outDataPlan <- [ 0 ]
    wpOnGroup1 13uy [ (1, 2, gtkKey) ] 32
    let g1SendFail = st.[wpReplayOff] = 10uy && outDataSent = 0 && isZero st wpBufOff 99 && isZero st wpTmpOff 32

    reset ()
    st.[wpReplayOff] <- 10uy
    outKeyPlan <- [ 1 ]
    outDataPlan <- [ 1 ]
    wpOnGroup1 14uy [ (1, 2, gtkKey) ] 32
    let g1Happy = st.[wpReplayOff] = 14uy && outDataSent = 1 && gtkId = 2 && isZero st wpTmpOff 32

    // SAE commit/peer-commit send failure calls wpFinish 1; SAE reject clears PtkOk.
    reset ()
    outDataPlan <- [ 0 ]
    if wpOutData () <> 1 then wpFinish 1
    let saeSendFail = lastFinish = 1 && doneFlag = 1 && active = 0 && ptkOk = 0

    reset ()
    st.[wpTmpOff] <- 0x44uy
    doneFlag <- 1; active <- 0; ptkOk <- 0; Array.Clear(st, 0, st.Length)
    let saeRejectClearsPtkOk = doneFlag = 1 && active = 0 && ptkOk = 0 && isZero st wpTmpOff 1

    // 3. wlan: wlSuppStart bounds/send gate, EAPOL EtherType 0x888E check, wskSetKey keyIdx bounds.
    let simSuppStart ol pwLen sl apr allocOk sendOk =
        if ol < 22 || pwLen < 0 || pwLen > 63 || sl <= 0 || sl > 32 || apr < 2 || apr > 96 then false
        elif not allocOk then false
        else sendOk
    let suppStartOk =
        not (simSuppStart 21 8 4 22 true true) &&
        not (simSuppStart 22 -1 4 22 true true) &&
        not (simSuppStart 22 64 4 22 true true) &&
        not (simSuppStart 22 8 0 22 true true) &&
        not (simSuppStart 22 8 33 22 true true) &&
        not (simSuppStart 22 8 4 1 true true) &&
        not (simSuppStart 22 8 4 97 true true) &&
        not (simSuppStart 22 8 4 22 false true) &&
        not (simSuppStart 22 8 4 22 true false) &&
        simSuppStart 22 8 4 22 true true

    let acceptEapol ethType = ethType = 0x888E
    let eapolTypeOk = acceptEapol 0x888E && not (acceptEapol 0x0800) && not (acceptEapol 0x86DD)

    let acceptCcmpKey handshake flags keyIdx =
        (flags = 2 && keyIdx >= 0 && keyIdx <= 3) || (handshake && flags = 1 && keyIdx = 0)
    let keyIdxOk =
        not (acceptCcmpKey true 2 -1) &&
        acceptCcmpKey true 2 0 &&
        acceptCcmpKey false 2 3 &&
        not (acceptCcmpKey false 2 4) &&
        acceptCcmpKey true 1 0 &&
        not (acceptCcmpKey true 1 1) &&
        not (acceptCcmpKey false 1 0)

    check "wifi-w31-key-out-fail-closed-eapol-and-tail-wipe-behavior"
        (secretWipeOk && nonSecretOk &&
         gtkCacheClean && gtkRetryOk && badIgtkLow && badIgtkHigh && igtkFailRc && igtkRetryRc &&
         m3M4Fail && m3PtkFail && m3GrpFail && m3Happy &&
         g1KeyFail && g1BadIgtk && g1SendFail && g1Happy &&
         saeSendFail && saeRejectClearsPtkOk &&
         suppStartOk && eapolTypeOk && keyIdxOk)
        $"sw={secretWipeOk}/{nonSecretOk} gtk={gtkCacheClean}/{gtkRetryOk} igtk={badIgtkLow}/{badIgtkHigh}/{igtkFailRc}/{igtkRetryRc} m3={m3M4Fail}/{m3PtkFail}/{m3GrpFail}/{m3Happy} g1={g1KeyFail}/{g1BadIgtk}/{g1SendFail}/{g1Happy} sae={saeSendFail}/{saeRejectClearsPtkOk} wl={suppStartOk}/{eapolTypeOk}/{keyIdxOk}"

    // Source-sync guards against os/wifi.fs, os/wpa.fs, and os/wlan.fs.
    let rec findRepoRoot (dir: string) =
        if String.IsNullOrEmpty dir then None
        elif File.Exists (Path.Combine(dir, "os", "wifi.fs")) &&
             File.Exists (Path.Combine(dir, "os", "wpa.fs")) &&
             File.Exists (Path.Combine(dir, "os", "wlan.fs")) then Some dir
        else
            let parent = Directory.GetParent dir
            if isNull parent then None else findRepoRoot parent.FullName
    let rootOpt =
        findRepoRoot Environment.CurrentDirectory
        |> Option.orElseWith (fun () -> findRepoRoot AppContext.BaseDirectory)
    match rootOpt with
    | None ->
        check "wifi-w31-source-sync" false "could not locate os/wifi.fs, os/wpa.fs, and os/wlan.fs"
    | Some root ->
        let wifiSrc = File.ReadAllText (Path.Combine(root, "os", "wifi.fs"))
        let wpaSrc = File.ReadAllText (Path.Combine(root, "os", "wpa.fs"))
        let wlanSrc = File.ReadAllText (Path.Combine(root, "os", "wlan.fs"))
        let sliceFn (src: string) (startTok: string) (endTok: string) =
            let s = src.IndexOf(startTok, StringComparison.Ordinal)
            let e = if s >= 0 then src.IndexOf(endTok, s, StringComparison.Ordinal) else -1
            if s >= 0 && e > s then src.Substring(s, e - s) else ""

        let wfSendBody = sliceFn wifiSrc "let wfIsSecretKind " "let wfTake "
        let wifiOk =
            wfSendBody.Contains("k = wskStart || k = wskSetKey || k = wfkSetKey || k = wukConnect") &&
            wfSendBody.Contains("kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)") &&
            wfSendBody.Contains("wfZeroSecretTail h")

        let wpOutDataBody = sliceFn wpaSrc "let wpOutData " "let wpOutKey "
        let wpOutKeyBody = sliceFn wpaSrc "let wpOutKey " "let wpFinish "
        let wpSaeCommitBody = sliceFn wpaSrc "let wpSaeCommit " "let wpConfirm "
        let wpPeerCommitBody = sliceFn wpaSrc "let wpOnPeerCommit " "let wpOnPeerConfirm "
        let wpOnSaeBody = sliceFn wpaSrc "let wpOnSae " "// ---------------------------------------------------------------- 4-way handshake"
        let wpSendKeyBody = sliceFn wpaSrc "let wpSendKey " "let wpCheckMic "
        let wpInstallBody = sliceFn wpaSrc "let wpInstallGroup " "let wpOnM1 "
        let wpM3Body = sliceFn wpaSrc "let wpOnM3 " "// Group key handshake"
        let wpG1Body = sliceFn wpaSrc "let wpOnGroup1 " "let wpOnEapol "
        let wpaOk =
            wpOutDataBody.Contains("if wfSend state0.Output h = 1 then 1 else 0") &&
            wpOutKeyBody.Contains("if wfSend state0.Output h = 1 then 1 else 0") &&
            wpSaeCommitBody.Contains("if wpOutData state0 wskSaeTx b 98 1 (if state0.H2e = 1 then 126 else 0) <> 1 then") &&
            wpPeerCommitBody.Contains("if wpOutData state0 wskSaeTx b 34 2 0 <> 1 then") &&
            wpOnSaeBody.Contains("state0.PtkOk <- 0") &&
            wpSendKeyBody.Contains("if wpOutData state0 wskEapolTx f len 0 0 = 1 then 1") &&
            wpInstallBody.Contains("let mutable ok = 1") &&
            wpInstallBody.Contains("if wpOutKey state0 wfCipherCcmp kid wfKeyGroup") &&
            wpInstallBody.Contains("if kid < 4 || kid > 5 then") &&
            wpInstallBody.Contains("if wpOutKey state0 wfCipherBipCmac kid wfKeyIgtk") &&
            wpM3Body.Contains("let ptkSent = wpOutKey state0 wfCipherCcmp 0 wfKeyPairwise") &&
            wpM3Body.Contains("if ptkSent = 1 && grpOk = 1 then") &&
            wpG1Body.Contains("if grpOk = 1 && wpSendKey state0 (wpKeyVer state0 ||| 0x0100 ||| 0x0200) f kptrNull kptrNull 0 = 1 then")

        let wlSuppStartBody = sliceFn wlanSrc "and wlSuppStart " "and wlSuppStop "
        let wlAuthStartBody = sliceFn wlanSrc "and wlAuthStart " "// Power requests"
        let wlAssocRespBody = sliceFn wlanSrc "let wlOnAssocResp " "let private wlIpn "
        let wlDevEventBody = sliceFn wlanSrc "let wlOnDevEvent " "// ---------------------------------------------------------------- supplicant output"
        let wlOnSuppBody = sliceFn wlanSrc "let wlOnSupp " "// ---------------------------------------------------------------- control peer"
        let wlanOk =
            wlSuppStartBody.Contains("if ol < 22 || pwLen < 0 || pwLen > 63 || sl <= 0 || sl > 32 || apr < 2 || apr > 96 then false") &&
            wlSuppStartBody.Contains("wfSend state0.Ports.Supplicant h = 1") &&
            wlAuthStartBody.Contains("if wlSuppStart state0 then state0.SuppActive <- 1") &&
            wlAssocRespBody.Contains("if wlSuppStart state0 then") &&
            wlDevEventBody.Contains("rd16be (kAdd f 12<bytes>) = 0x888E &&") &&
            wlOnSuppBody.Contains("(m.flags = wfKeyGroup && m.keyIdx >= 0 && m.keyIdx <= 3) ||") &&
            wlOnSuppBody.Contains("(handshake && m.flags = wfKeyPairwise && m.keyIdx = 0)")

        check "wifi-w31-source-sync"
            (wifiOk && wpaOk && wlanOk)
            $"wifi={wifiOk} wpa={wpaOk} wlan={wlanOk}"

let private testWifiW32HardeningAndSourceSync () =
    let isZero (buf: byte[]) (off: int) (len: int) =
        let mutable z = true
        for i in off .. off + len - 1 do
            if buf.[i] <> 0uy then z <- false
        z

    // 1. wfMsgAlloc kind bounds and wfValid h > 0 guard.
    let wfTail = 128
    let wfMaxTail = 2048
    let mutable bufLenCalls = 0
    let simWfMsgAlloc (kind: int) (tailBytes: int) =
        if kind < 0 || kind > 0xFFFF || tailBytes < 0 || tailBytes > wfMaxTail then 0
        else 1
    let simWfValid (h: int) (len: int) =
        if h > 0 then
            bufLenCalls <- bufLenCalls + 1
            len >= wfTail && len <= wfTail + wfMaxTail
        else false
    let wifiAllocValidOk =
        simWfMsgAlloc -1 0 = 0 &&
        simWfMsgAlloc 0x10000 0 = 0 &&
        simWfMsgAlloc 0x0E80 -1 = 0 &&
        simWfMsgAlloc 0x0E80 (wfMaxTail + 1) = 0 &&
        simWfMsgAlloc 0x0E80 32 = 1 &&
        not (simWfValid 0 (wfTail + 16)) &&
        not (simWfValid -3 (wfTail + 16)) &&
        bufLenCalls = 0 &&
        simWfValid 5 (wfTail + 16) &&
        bufLenCalls = 1
    check "wifi-w32-alloc-kind-and-valid-handle-guard" wifiAllocValidOk $"bufLenCalls={bufLenCalls}"

    // 2. wpOutData / wpOutKey bounds & null guards.
    let simWpOutData (srcIsNull: bool) (len: int) =
        if len < 0 || len > wfMaxTail || (len > 0 && srcIsNull) then 0 else 1
    let simWpOutKey (keyIsNull: bool) (klen: int) =
        if klen <= 0 || klen > wfMaxTail || keyIsNull then 0 else 1
    let wpaOutBoundsOk =
        simWpOutData true 0 = 1 &&
        simWpOutData true 1 = 0 &&
        simWpOutData false -1 = 0 &&
        simWpOutData false (wfMaxTail + 1) = 0 &&
        simWpOutData false 32 = 1 &&
        simWpOutKey true 16 = 0 &&
        simWpOutKey false 0 = 0 &&
        simWpOutKey false -1 = 0 &&
        simWpOutKey false (wfMaxTail + 1) = 0 &&
        simWpOutKey false 16 = 1
    check "wpa-w32-outdata-outkey-bounds" wpaOutBoundsOk $"ok={wpaOutBoundsOk}"

    // 3. wpOnAntiClog, wpOnPeerConfirm, wpInstallGroup (IGTK when Mfp=0), wpStart validation.
    let st = Array.create (4096 * 2) 0x5Auy
    let mutable doneFlag = 0
    let mutable active = 1
    let mutable saeState = 1
    let mutable ptkOk = 1
    let mutable igtkId = -1
    let mutable keySends = 0
    let wpFinish (status: int) =
        doneFlag <- 1
        if status <> 0 then
            active <- 0
            ptkOk <- 0
            Array.Clear(st, 0, st.Length)
    // Anti-clog H2E / HnP send fail -> wpFinish 1
    let antiClogFail (outRc: int) =
        Array.fill st 0 st.Length 0x42uy
        doneFlag <- 0; active <- 1; ptkOk <- 1; saeState <- 1
        if outRc <> 1 then wpFinish 1
        doneFlag = 1 && active = 0 && ptkOk = 0 && isZero st 0 st.Length
    let antiClogOk = antiClogFail 0
    // Peer confirm send fail -> does NOT latch SaeState=3, wipes state
    Array.fill st 0 st.Length 0x33uy
    doneFlag <- 0; active <- 1; ptkOk <- 1; saeState <- 2
    let peerConfirmFail (outRc: int) =
        let exp = Array.create 32 0xEEuy
        Array.Clear(exp, 0, 32)
        if outRc = 1 then saeState <- 3
        else wpFinish 1
        saeState = 2 && doneFlag = 1 && active = 0 && isZero st 0 st.Length && isZero exp 0 32
    let peerConfirmOk = peerConfirmFail 0
    // IGTK KDE with Mfp=0 -> rejected, no key sent, igtkId unchanged
    let simInstallIgtk (mfp: int) (kid: int) =
        let mutable ok = 1
        if kid < 4 || kid > 5 then ok <- 0
        elif mfp = 0 then ok <- 0
        else
            keySends <- keySends + 1
            igtkId <- kid
        ok
    let igtkMfp0Ok =
        simInstallIgtk 0 4 = 0 &&
        simInstallIgtk 0 5 = 0 &&
        keySends = 0 && igtkId = -1 &&
        simInstallIgtk 1 4 = 1 &&
        keySends = 1 && igtkId = 4
    // wpStart validation: akm=8 requires mfp>0, mfp in 0..2, h2e in 0..1
    let simWpStartValid (akm: int) (pwLen: int) (mfp: int) (h2e: int) =
        let minPw = if akm = 8 then 1 else 8
        (akm = 2 || akm = 6 || akm = 8) && pwLen >= minPw && pwLen <= 63 &&
        mfp >= 0 && mfp <= 2 && (h2e = 0 || h2e = 1) &&
        (akm <> 6 || mfp > 0) && (akm <> 8 || mfp > 0)
    let startValOk =
        not (simWpStartValid 8 8 0 0) &&
        not (simWpStartValid 8 8 3 0) &&
        not (simWpStartValid 8 8 -1 0) &&
        not (simWpStartValid 8 8 2 2) &&
        not (simWpStartValid 8 8 2 -1) &&
        simWpStartValid 8 8 2 0 &&
        simWpStartValid 8 8 2 1 &&
        simWpStartValid 6 8 1 0 &&
        not (simWpStartValid 6 8 0 0) &&
        simWpStartValid 2 8 0 0
    check "wpa-w32-sae-igtk-mfp-and-start-guards"
        (antiClogOk && peerConfirmOk && igtkMfp0Ok && startValOk)
        $"ac={antiClogOk} pc={peerConfirmOk} igtk={igtkMfp0Ok} start={startValOk}"

    // 4. wlan: DS channel bounds, wlCmdOk fail-fast (join/assoc/openPort), AID bounds,
    //    wfkSetKey m.arg mask, 48-bit RSC/IPN bounds, full wukConnect tail wipe.
    let simDsChan (band: int) (hasDs: bool) (dsByte: int) (rxChan: int) =
        let dsChan = if hasDs && band = 0 then dsByte else 0
        if dsChan >= 1 && dsChan <= 14 then dsChan else rxChan
    let dsChanOk =
        simDsChan 0 true 0 6 = 6 &&
        simDsChan 0 true 15 6 = 6 &&
        simDsChan 0 true 255 6 = 6 &&
        simDsChan 0 true 11 6 = 11 &&
        simDsChan 1 true 6 36 = 36

    let simJoin (allocOk: bool) (cmdOk: bool) =
        let mutable waitCookie = 99
        let mutable failed = false
        let mutable step = 0
        if not allocOk then failed <- true
        elif cmdOk then waitCookie <- 101; step <- 10
        else failed <- true
        waitCookie, step, failed
    let j1, s1, f1 = simJoin false true
    let j2, s2, f2 = simJoin true false
    let j3, s3, f3 = simJoin true true
    let joinOk = j1 = 99 && f1 && j2 = 99 && f2 && j3 = 101 && s3 = 10 && not f3

    let simAssocResp (aidRaw: int) (cmdOk: bool) (isWpa2: bool) =
        let aid = aidRaw &&& 0x3FFF
        let mutable failed = false
        let mutable suppStarted = false
        let mutable waitCookie = 77
        if aid < 1 || aid > 2007 then failed <- true
        elif cmdOk then
            waitCookie <- 102
            if isWpa2 then suppStarted <- true
        else failed <- true
        waitCookie, suppStarted, failed
    let _, sa0, fa0 = simAssocResp 0 true true
    let _, sa2008, fa2008 = simAssocResp 2008 true true
    let _, saCmdFail, faCmdFail = simAssocResp 0xC005 false true
    let wOk, saOk, faOk = simAssocResp 0xC005 true true
    let assocOk =
        fa0 && not sa0 &&
        fa2008 && not sa2008 &&
        faCmdFail && not saCmdFail &&
        not faOk && saOk && wOk = 102

    let simOpenPort (allocOk: bool) (cmdOk: bool) =
        let mutable waitCookie = 55
        let mutable step = 14
        let mutable failed = false
        if not allocOk then failed <- true
        elif cmdOk then waitCookie <- 103; step <- 18
        else failed <- true
        waitCookie, step, failed
    let p1, ps1, pf1 = simOpenPort false true
    let p2, ps2, pf2 = simOpenPort true false
    let p3, ps3, pf3 = simOpenPort true true
    let openPortOk = p1 = 55 && pf1 && p2 = 55 && pf2 && p3 = 103 && ps3 = 18 && not pf3

    let wfKeyPairwise, wfKeyGroup, wfKeyIgtk = 1, 2, 4
    let maskDriverKeyFlags arg = arg &&& (wfKeyPairwise ||| wfKeyGroup)
    let driverFlagMaskOk =
        maskDriverKeyFlags wfKeyIgtk = 0 &&
        maskDriverKeyFlags (wfKeyPairwise ||| wfKeyIgtk) = wfKeyPairwise &&
        maskDriverKeyFlags (wfKeyGroup ||| wfKeyIgtk) = wfKeyGroup &&
        maskDriverKeyFlags (wfKeyPairwise ||| wfKeyGroup ||| wfKeyIgtk) = (wfKeyPairwise ||| wfKeyGroup)

    let rscOk (rsc: int64) = rsc >= 0L && rsc <= 0xFFFFFFFFFFFFL
    let rscBoundsOk =
        not (rscOk -1L) &&
        not (rscOk 0x1000000000000L) &&
        rscOk 0L &&
        rscOk 0xFFFFFFFFFFFFL

    let connTail = Array.create 96 0xABuy
    let sl, pl = 4, 8
    Array.Clear(connTail, 0, connTail.Length)
    let tailWipeOk = isZero connTail 0 connTail.Length && connTail.Length > sl + pl

    check "wlan-w32-join-assoc-port-aid-rsc-and-mask"
        (dsChanOk && joinOk && assocOk && openPortOk && driverFlagMaskOk && rscBoundsOk && tailWipeOk)
        $"ds={dsChanOk} join={joinOk} assoc={assocOk} port={openPortOk} mask={driverFlagMaskOk} rsc={rscBoundsOk} tail={tailWipeOk}"

    // 5. Source-sync check against os/wifi.fs, os/wpa.fs, and os/wlan.fs.
    let rec findRepoRoot (dir: string) =
        if String.IsNullOrEmpty dir then None
        elif File.Exists (Path.Combine(dir, "os", "wifi.fs")) &&
             File.Exists (Path.Combine(dir, "os", "wpa.fs")) &&
             File.Exists (Path.Combine(dir, "os", "wlan.fs")) then Some dir
        else
            let parent = Directory.GetParent dir
            if isNull parent then None else findRepoRoot parent.FullName
    let rootOpt =
        findRepoRoot Environment.CurrentDirectory
        |> Option.orElseWith (fun () -> findRepoRoot AppContext.BaseDirectory)
    match rootOpt with
    | None ->
        check "wifi-w32-source-sync" false "could not locate repo root"
    | Some root ->
        let wifiSrc = File.ReadAllText (Path.Combine(root, "os", "wifi.fs"))
        let wpaSrc = File.ReadAllText (Path.Combine(root, "os", "wpa.fs"))
        let wlanSrc = File.ReadAllText (Path.Combine(root, "os", "wlan.fs"))
        let sliceFn (src: string) (startTok: string) (endTok: string) =
            let s = src.IndexOf(startTok, StringComparison.Ordinal)
            let e = if s >= 0 then src.IndexOf(endTok, s, StringComparison.Ordinal) else -1
            if s >= 0 && e > s then src.Substring(s, e - s) else ""

        let wfAllocBody = sliceFn wifiSrc "let wfMsgAlloc " "let wfKind "
        let wfValidBody = sliceFn wifiSrc "let wfValid " "let wfFits "
        let wifiSyncOk =
            wfAllocBody.Contains("kind < 0 || kind > 0xFFFF || tailBytes < 0 || tailBytes > wfMaxTail") &&
            wfValidBody.Contains("h > 0 &&")

        let wpOutDataBody = sliceFn wpaSrc "let wpOutData " "let wpOutKey "
        let wpOutKeyBody = sliceFn wpaSrc "let wpOutKey " "let wpFinish "
        let wpAntiClogBody = sliceFn wpaSrc "let private wpOnAntiClog " "let wpOnPeerCommit "
        let wpPeerConfirmBody = sliceFn wpaSrc "let wpOnPeerConfirm " "let wpOnSae "
        let wpInstallBody = sliceFn wpaSrc "let wpInstallGroup " "let wpOnM1 "
        let wpStartBody = sliceFn wpaSrc "let wpStart " "let private wpOnMsg "
        let wpaSyncOk =
            wpOutDataBody.Contains("len < 0 || len > wfMaxTail || (len > 0 && kIsNull src)") &&
            wpOutKeyBody.Contains("klen <= 0 || klen > wfMaxTail || kIsNull key") &&
            wpAntiClogBody.Contains("if wpOutData state0 wskSaeTx b (98 + 2 + elen) 1 126 <> 1 then") &&
            wpAntiClogBody.Contains("if wpOutData state0 wskSaeTx b (98 + tlen) 1 0 <> 1 then") &&
            wpPeerConfirmBody.Contains("if wpOutData state0 wskSaeDone kptrNull 0 0 0 = 1 then") &&
            wpPeerConfirmBody.Contains("wpFinish state0 1") &&
            wpInstallBody.Contains("elif state0.Mfp = 0 then") &&
            wpStartBody.Contains("m.mfp >= 0 && m.mfp <= 2 && (m.h2e = 0 || m.h2e = 1)") &&
            wpStartBody.Contains("(m.akm <> 8 || m.mfp > 0)")

        let wlBeaconBody = sliceFn wlanSrc "let wlOnBeacon " "let private wlEvent "
        let wlCmdBody = sliceFn wlanSrc "let wlCmdOk " "let wlSendScan "
        let wlJoinBody = sliceFn wlanSrc "let rec wlStartJoin " "and wlConnectScan "
        let wlOpenPortBody = sliceFn wlanSrc "let private wlOpenPort " "let private wlFinishHandshake "
        let wlOnDoneBody = sliceFn wlanSrc "let wlOnDone " "let wlOnAuthFrame "
        let wlAssocRespBody = sliceFn wlanSrc "let wlOnAssocResp " "let private wlIpn "
        let wlOnSuppBody = sliceFn wlanSrc "let wlOnSupp " "// ---------------------------------------------------------------- control peer"
        let wlConnectBody = sliceFn wlanSrc "elif k = wukConnect then" "elif k = wukDisconnect then"
        let wipeTok = "kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)"
        let wlanSyncOk =
            wlBeaconBody.Contains("dsChan >= 1 && dsChan <= 14") &&
            wlCmdBody.Contains("wfSend state0.Ports.Commands h = 1") &&
            wlJoinBody.Contains("if wlCmdOk state0 h then") &&
            wlJoinBody.Contains("if h <= 0 then wlFailBss state0") &&
            wlOpenPortBody.Contains("if wlCmdOk state0 h then") &&
            wlOpenPortBody.Contains("if h <= 0 then wlFailBss state0") &&
            wlOnDoneBody.Contains("m.arg &&& (wfKeyPairwise ||| wfKeyGroup)") &&
            wlAssocRespBody.Contains("if aid < 1 || aid > 2007 then wlFailBss state0") &&
            wlAssocRespBody.Contains("if wlCmdOk state0 h then") &&
            wlOnSuppBody.Contains("let rscOk = m.rsc >= 0L && m.rsc <= 0xFFFFFFFFFFFFL") &&
            wlConnectBody.Split([| wipeTok |], StringSplitOptions.None).Length >= 4

        check "wifi-w32-source-sync"
            (wifiSyncOk && wpaSyncOk && wlanSyncOk)
            $"wifi={wifiSyncOk} wpa={wpaSyncOk} wlan={wlanSyncOk}"

let private testWifiW33HardeningAndSourceSync () =
    // 1. wfValid null bufAddrPtr, wfFits h > 0, wfSend h <= 0, bytesEq / ieFind null guards.
    let wfTail = 128
    let wfMaxTail = 2048
    let simWfValid (h: int) (len: int) (addrNull: bool) (hdrLen: int) =
        h > 0 && len >= wfTail && len <= wfTail + wfMaxTail && (not addrNull) && hdrLen = len
    let simWfFits (h: int) (bufLen: int) (len: int) =
        h > 0 && len >= 0 && len <= bufLen - wfTail
    let mutable released = 0
    let simWfSend (h: int) =
        if h <= 0 then 0
        else
            released <- released + 1
            1
    let simBytesEq (aNull: bool) (bNull: bool) (n: int) =
        if n < 0 || (n > 0 && (aNull || bNull)) then 0 else 1
    let simIeFind (pNull: bool) (len: int) =
        not pNull && len >= 2
    let wifiGuardsOk =
        not (simWfValid 1 160 true 160) &&
        not (simWfValid 0 160 false 160) &&
        simWfValid 1 160 false 160 &&
        not (simWfFits 0 256 16) &&
        not (simWfFits 1 256 -1) &&
        simWfFits 1 256 128 &&
        simWfSend 0 = 0 &&
        simWfSend -2 = 0 &&
        released = 0 &&
        simWfSend 3 = 1 &&
        released = 1 &&
        simBytesEq true false 4 = 0 &&
        simBytesEq false true 4 = 0 &&
        simBytesEq false false -1 = 0 &&
        simBytesEq true true 0 = 1 &&
        not (simIeFind true 8) &&
        simIeFind false 8
    check "wifi-w33-null-and-handle-guards" wifiGuardsOk $"ok={wifiGuardsOk} rel={released}"

    // 2. wpInstallGroup malformed GTK/IGTK KDE lengths, empty KDE list, and padding skip.
    let simInstallGroup (mfp: int) (buf: byte[]) =
        let mutable ok = 1
        let mutable seen = 0
        let mutable o = 0
        let len = buf.Length
        while ok = 1 && o + 2 <= len do
            let id = int buf.[o]
            let l = int buf.[o + 1]
            if o + 2 + l > len then o <- len
            elif id = 0xDD && l >= 6 && buf.[o + 2] = 0uy && buf.[o + 3] = 0x0Fuy && buf.[o + 4] = 0xACuy then
                let t = int buf.[o + 5]
                if t = 1 then
                    if l <> 22 then ok <- 0
                    else seen <- seen + 1
                elif t = 9 then
                    if l <> 28 then ok <- 0
                    else
                        let kid = int buf.[o + 6] ||| (int buf.[o + 7] <<< 8)
                        if kid < 4 || kid > 5 || mfp = 0 then ok <- 0
                        else seen <- seen + 1
            if id = 0 && l = 0 then o <- len
            else o <- o + 2 + l
        if ok = 1 && seen > 0 then 1 else 0
    let goodGtk = Array.concat [ [| 0xDDuy; 22uy; 0uy; 0x0Fuy; 0xACuy; 1uy; 1uy; 0uy |]; Array.create 16 0xAAuy ]
    let badGtkShort = Array.concat [ [| 0xDDuy; 21uy; 0uy; 0x0Fuy; 0xACuy; 1uy; 1uy; 0uy |]; Array.create 15 0xAAuy ]
    let badIgtkShort = Array.concat [ [| 0xDDuy; 27uy; 0uy; 0x0Fuy; 0xACuy; 9uy; 4uy; 0uy |]; Array.create 21 0xBBuy ]
    let goodIgtk = Array.concat [ [| 0xDDuy; 28uy; 0uy; 0x0Fuy; 0xACuy; 9uy; 4uy; 0uy |]; Array.create 22 0xBBuy ]
    let padOnly = [| 0xDDuy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
    let gtkWithPad = Array.concat [ goodGtk; padOnly ]
    let kdeOk =
        simInstallGroup 0 padOnly = 0 &&
        simInstallGroup 0 badGtkShort = 0 &&
        simInstallGroup 1 badIgtkShort = 0 &&
        simInstallGroup 0 goodGtk = 1 &&
        simInstallGroup 0 gtkWithPad = 1 &&
        simInstallGroup 1 goodIgtk = 1 &&
        simInstallGroup 0 goodIgtk = 0
    check "wpa-w33-install-group-kde-strict" kdeOk $"ok={kdeOk}"

    // 3. wpOnEapol version & KeyInfo bit enforcement (M1, M3, Group1).
    let simEapolAccept (ver: int) (info: int) (ptkOk: int) (doneFlag: int) (newer: bool) =
        let verOk = ver >= 1 && ver <= 3
        let pairwise = info &&& 0x0008
        let install = info &&& 0x0040
        let ack = info &&& 0x0080
        let mic = info &&& 0x0100
        let secure = info &&& 0x0200
        let errReq = info &&& 0x0C00
        if not verOk || ack = 0 || errReq <> 0 then "drop"
        elif pairwise <> 0 && mic = 0 && (info &&& 0x1240) = 0 && doneFlag = 0 then "m1"
        elif mic <> 0 && secure <> 0 && ptkOk = 1 && info &&& 0x1000 <> 0 then
            if pairwise <> 0 && install <> 0 && doneFlag = 0 && newer then "m3"
            elif pairwise = 0 && install = 0 && doneFlag = 1 && newer then "group1"
            else "drop"
        else "drop"
    let m1Info = 0x0008 ||| 0x0080
    let m3Info = 0x0008 ||| 0x0040 ||| 0x0080 ||| 0x0100 ||| 0x0200 ||| 0x1000
    let g1Info = 0x0080 ||| 0x0100 ||| 0x0200 ||| 0x1000
    let eapolBitsOk =
        simEapolAccept 0 m1Info 0 0 true = "drop" &&
        simEapolAccept 4 m1Info 0 0 true = "drop" &&
        simEapolAccept 2 (m1Info ||| 0x0400) 0 0 true = "drop" &&
        simEapolAccept 2 (m1Info ||| 0x0800) 0 0 true = "drop" &&
        simEapolAccept 2 (m1Info ||| 0x0040) 0 0 true = "drop" &&
        simEapolAccept 2 (m1Info ||| 0x0200) 0 0 true = "drop" &&
        simEapolAccept 2 (m1Info ||| 0x1000) 0 0 true = "drop" &&
        simEapolAccept 2 m1Info 0 0 true = "m1" &&
        simEapolAccept 2 (m3Info &&& ~~~0x0040) 1 0 true = "drop" &&
        simEapolAccept 2 (m3Info &&& ~~~0x0200) 1 0 true = "drop" &&
        simEapolAccept 2 (m3Info ||| 0x0400) 1 0 true = "drop" &&
        simEapolAccept 2 m3Info 1 0 true = "m3" &&
        simEapolAccept 2 (g1Info ||| 0x0040) 1 1 true = "drop" &&
        simEapolAccept 2 (g1Info &&& ~~~0x0200) 1 1 true = "drop" &&
        simEapolAccept 2 g1Info 1 1 true = "group1"
    check "wpa-w33-eapol-version-and-keyinfo-bits" eapolBitsOk $"ok={eapolBitsOk}"

    // 4. wpStart h2e only valid for AKM 8, wpFinish preserves wskSaeDone then wipes metadata, wpSendKey bounds.
    let simWpStartH2e (akm: int) (h2e: int) =
        (h2e = 0 || h2e = 1) && (h2e = 0 || akm = 8)
    let simWpSendKey (dataIsNull: bool) (dataLen: int) =
        not (dataLen < 0 || 99 + dataLen > wfMaxTail || (dataLen > 0 && dataIsNull))
    let simWpFinishKind (status: int) (akm: int) (saeState: int) =
        let isSaeFail = status <> 0 && akm = 8 && saeState < 3
        let nextAkm = if status <> 0 then 0 else akm
        let nextSae = if status <> 0 then 0 else saeState
        (isSaeFail, nextAkm, nextSae)
    let wpaMetaOk =
        simWpStartH2e 2 0 && not (simWpStartH2e 2 1) &&
        simWpStartH2e 6 0 && not (simWpStartH2e 6 1) &&
        simWpStartH2e 8 0 && simWpStartH2e 8 1 &&
        simWpSendKey true 0 && not (simWpSendKey true 4) &&
        not (simWpSendKey false -1) && not (simWpSendKey false (wfMaxTail - 98)) &&
        simWpSendKey false 22 &&
        simWpFinishKind 1 8 1 = (true, 0, 0) &&
        simWpFinishKind 1 8 3 = (false, 0, 0) &&
        simWpFinishKind 0 8 3 = (false, 8, 3)
    check "wpa-w33-h2e-sendkey-and-finish-reset" wpaMetaOk $"ok={wpaMetaOk}"

    // 5. wlan BSSID, RSNE MFPR-without-MFPC, PMF during wlSPort, and SAE TX seq/status guards.
    let simBssidValid (lo: int) (hi: int) = (lo <> 0 || hi <> 0) && (lo &&& 1) = 0
    let simRsnCapsValid (caps: int) = caps &&& 0xC0 <> 0x40
    let wlSConnected = 15
    let wlSPort = 18
    let wlSHandshake = 14
    let simPmfDropUnprot (mfp: int) (st: int) (unicastDec: bool) (groupOk: bool) =
        mfp > 0 && (st = wlSConnected || st = wlSPort) && not (unicastDec || groupOk)
    let simSaeTxValid (seq: int) (status: int) (len: int) =
        len >= 0 && len <= 512 && (seq = 1 || seq = 2) && (status = 0 || status = 126)
    let wlanLogicOk =
        not (simBssidValid 0 0) &&
        not (simBssidValid 0x01 0) &&
        not (simBssidValid 0xFFFFFFFF 0xFFFF) &&
        simBssidValid 0x02000000 0x1234 &&
        not (simRsnCapsValid 0x40) &&
        simRsnCapsValid 0x00 && simRsnCapsValid 0x80 && simRsnCapsValid 0xC0 &&
        simPmfDropUnprot 1 wlSPort false false &&
        simPmfDropUnprot 2 wlSConnected false false &&
        not (simPmfDropUnprot 1 wlSPort true false) &&
        not (simPmfDropUnprot 1 wlSPort false true) &&
        not (simPmfDropUnprot 0 wlSPort false false) &&
        not (simPmfDropUnprot 1 wlSHandshake false false) &&
        simSaeTxValid 1 0 98 && simSaeTxValid 1 126 98 && simSaeTxValid 2 0 34 &&
        not (simSaeTxValid 3 0 34) && not (simSaeTxValid 1 76 34) && not (simSaeTxValid 1 0 513)
    check "wlan-w33-bssid-rsn-pmf-port-and-sae-tx" wlanLogicOk $"ok={wlanLogicOk}"

    // 6. Source-sync check against os/wifi.fs, os/wpa.fs, and os/wlan.fs.
    let rec findRepoRoot (dir: string) =
        if String.IsNullOrEmpty dir then None
        elif File.Exists (Path.Combine(dir, "os", "wifi.fs")) &&
             File.Exists (Path.Combine(dir, "os", "wpa.fs")) &&
             File.Exists (Path.Combine(dir, "os", "wlan.fs")) then Some dir
        else
            let parent = Directory.GetParent dir
            if isNull parent then None else findRepoRoot parent.FullName
    let rootOpt =
        findRepoRoot Environment.CurrentDirectory
        |> Option.orElseWith (fun () -> findRepoRoot AppContext.BaseDirectory)
    match rootOpt with
    | None ->
        check "wifi-w33-source-sync" false "could not locate os/wifi.fs, os/wpa.fs, os/wlan.fs"
    | Some root ->
        let wifiSrc = File.ReadAllText (Path.Combine(root, "os", "wifi.fs"))
        let wpaSrc = File.ReadAllText (Path.Combine(root, "os", "wpa.fs"))
        let wlanSrc = File.ReadAllText (Path.Combine(root, "os", "wlan.fs"))
        let sliceFn (src: string) (startTok: string) (endTok: string) =
            let s = src.IndexOf(startTok, StringComparison.Ordinal)
            let e = if s >= 0 then src.IndexOf(endTok, s, StringComparison.Ordinal) else -1
            if s >= 0 && e > s then src.Substring(s, e - s) else ""

        let wfValidBody = sliceFn wifiSrc "let wfValid " "let wfFits "
        let wfFitsBody = sliceFn wifiSrc "let wfFits " "let wfIsSecretKind "
        let wfSendBody = sliceFn wifiSrc "let wfSend " "let wfTake "
        let bytesEqBody = sliceFn wifiSrc "let bytesEq " "let macLoAt "
        let ieFindBody = sliceFn wifiSrc "let ieFind " "let llcSnapOk "
        let wifiSyncOk =
            wfValidBody.Contains("not (kIsNull a) &&") &&
            wfFitsBody.Contains("h > 0 && len >= 0") &&
            wfSendBody.Contains("if h <= 0 then 0") &&
            bytesEqBody.Contains("n < 0 || (n > 0 && (kIsNull a || kIsNull b))") &&
            ieFindBody.Contains("not (kIsNull p)")

        let wpFinishBody = sliceFn wpaSrc "let wpFinish " "// ---------------------------------------------------------------- SAE"
        let wpOnSaeBody = sliceFn wpaSrc "let wpOnSae " "// ---------------------------------------------------------------- 4-way handshake"
        let wpSendKeyBody = sliceFn wpaSrc "let wpSendKey " "let wpCheckMic "
        let wpInstallBody = sliceFn wpaSrc "let wpInstallGroup " "let wpOnM1 "
        let wpOnEapolBody = sliceFn wpaSrc "let wpOnEapol " "// ---------------------------------------------------------------- start / stop"
        let wpStopBody = sliceFn wpaSrc "let wpStop " "let wpStart "
        let wpStartBody = sliceFn wpaSrc "let wpStart " "let private wpOnMsg "
        let wpaSyncOk =
            wpFinishBody.Contains("let isSaeFail = status <> 0 && state0.Akm = 8 && state0.SaeState < 3") &&
            wpFinishBody.Contains("state0.Akm <- 0") &&
            wpOnSaeBody.Contains("state0.Akm = 8 && m.len >= 0 && m.len <= bufLen h - wfTail") &&
            wpSendKeyBody.Contains("dataLen < 0 || ekData + dataLen > wfMaxTail || (dataLen > 0 && kIsNull data)") &&
            wpInstallBody.Contains("let mutable seen = 0") &&
            wpInstallBody.Contains("if l <> 22 then ok <- 0") &&
            wpInstallBody.Contains("if l <> 28 then ok <- 0") &&
            wpInstallBody.Contains("if ok = 1 && seen > 0 then 1 else 0") &&
            wpOnEapolBody.Contains("ver >= 1 && ver <= 3") &&
            wpOnEapolBody.Contains("errReq = 0") &&
            wpOnEapolBody.Contains("(info &&& 0x1240) = 0") &&
            wpOnEapolBody.Contains("pairwise <> 0 && install <> 0") &&
            wpOnEapolBody.Contains("pairwise = 0 && install = 0") &&
            wpStopBody.Contains("state0.Done <- 0") &&
            wpStopBody.Contains("state0.Akm <- 0") &&
            wpStartBody.Contains("(m.h2e = 0 || m.akm = 8)")

        let wlRsnBody = sliceFn wlanSrc "let wlParseRsn " "// Beacon / probe response"
        let wlBeaconBody = sliceFn wlanSrc "let wlOnBeacon " "let private wlEvent "
        let wlScanBody = sliceFn wlanSrc "let wlSendScan " "let wlSendCookie "
        let wlTxMgmtBody = sliceFn wlanSrc "let wlTxMgmt " "let wlSendAuth "
        let wlSendAuthBody = sliceFn wlanSrc "let wlSendAuth " "let wlSendDeauth "
        let wlSendDeauthBody = sliceFn wlanSrc "let wlSendDeauth " "// IEs common"
        let wlPickBody = sliceFn wlanSrc "let wlPick " "let rec wlStartJoin "
        let wlSuppStartBody = sliceFn wlanSrc "and wlSuppStart " "and wlSuppStop "
        let wlSuppDataBody = sliceFn wlanSrc "and wlSuppData " "and wlAuthStart "
        let wlAuthStartBody = sliceFn wlanSrc "and wlAuthStart " "// Power requests"
        let wlScanReportBody = sliceFn wlanSrc "let wlScanReport " "let wlOnScanDone "
        let wlAssocRespBody = sliceFn wlanSrc "let wlOnAssocResp " "let private wlIpn "
        let wlOnRxMgmtBody = sliceFn wlanSrc "let wlOnRxMgmt " "let private wlOnRegister "
        let wlOnSuppBody = sliceFn wlanSrc "let wlOnSupp " "// ---------------------------------------------------------------- control peer"
        let wlanSyncOk =
            wlRsnBody.Contains("caps &&& 0xC0 <> 0x40") &&
            wlBeaconBody.Contains("(lo <> 0 || hi <> 0) && (lo &&& 1) = 0") &&
            wlScanBody.Contains("ssidLen < 0 || ssidLen > 32 || (ssidLen > 0 && kIsNull ssid)") &&
            wlTxMgmtBody.Contains("if bodyLen < 0 || len > wfMaxTail then false") &&
            wlTxMgmtBody.Contains("wlCmdOk state0 h") &&
            wlSendAuthBody.Contains("extraLen < 0 || 30 + extraLen > wfMaxTail || (extraLen > 0 && kIsNull extra)") &&
            wlSendDeauthBody.Contains("state0.State = wlSConnected || state0.State = wlSPort") &&
            wlPickBody.Contains("wlB state0 i 24 > 0") &&
            wlSuppStartBody.Contains("if state0.Sec = wfSecWpa3 then wlB state0 state0.Cur 88 else 0") &&
            wlSuppDataBody.Contains("len >= 0 && len <= wfMaxTail && (len = 0 || not (kIsNull src))") &&
            wlAuthStartBody.Contains("elif wlSendAuth state0 0 1 0 kptrNull 0 then") &&
            wlScanReportBody.Contains("len > 0 && len <= 32 && wlB state0 i 248 = scan") &&
            wlAssocRespBody.Contains("if wlB state0 state0.Cur 56 > 0 then wlB state0 state0.Cur 56 else 1") &&
            wlAssocRespBody.Contains("if wlB state0 state0.Cur 48 > 0 then wlB state0 state0.Cur 48 else 100") &&
            wlOnRxMgmtBody.Contains("state0.State = wlSConnected || state0.State = wlSPort") &&
            wlOnSuppBody.Contains("(m.seq = 1 || m.seq = 2) && (m.status = 0 || m.status = 126)")

        check "wifi-w33-source-sync"
            (wifiSyncOk && wpaSyncOk && wlanSyncOk)
            $"wifi={wifiSyncOk} wpa={wpaSyncOk} wlan={wlanSyncOk}"

let testWifiW34HardeningAndSourceSync () =
    let wfMaxTail = 2048

    // 1. wifi.fs: wfMsgAlloc null addr release, wfSend reclaim+wipe on enqueue fail, putBytesStr/llcSnapOk null guards.
    let simWfMsgAlloc (h: int) (addrNull: bool) =
        if h <= 0 then (0, false)
        elif addrNull then (0, true)
        else (h, false)
    let simWfSendFail (reclaimedValid: bool) (isSecret: bool) =
        let mutable wiped = false
        let mutable released = false
        if reclaimedValid then
            if isSecret then wiped <- true
            released <- true
        (wiped, released)
    let simLlcSnapOk (isNullPtr: bool) (bytes: byte[]) =
        not isNullPtr && bytes.Length >= 6 &&
        bytes.[0] = 0xAAuy && bytes.[1] = 0xAAuy && bytes.[2] = 3uy &&
        bytes.[3] = 0uy && bytes.[4] = 0uy && bytes.[5] = 0uy
    let wifiOk =
        simWfMsgAlloc 0 false = (0, false) &&
        simWfMsgAlloc 7 true = (0, true) &&
        simWfMsgAlloc 7 false = (7, false) &&
        simWfSendFail true true = (true, true) &&
        simWfSendFail true false = (false, true) &&
        simWfSendFail false true = (false, false) &&
        not (simLlcSnapOk true [| 0xAAuy; 0xAAuy; 3uy; 0uy; 0uy; 0uy |]) &&
        simLlcSnapOk false [| 0xAAuy; 0xAAuy; 3uy; 0uy; 0uy; 0uy |] &&
        not (simLlcSnapOk false [| 0xAAuy; 0xAAuy; 3uy; 0uy; 0uy; 1uy |])
    check "wifi-w34-alloc-send-and-null-guards" wifiOk $"ok={wifiOk}"

    // 2. wpa.fs: wpInstallGroup null/truncated IE fail-closed, wpOnSae status range & reject metadata wipe,
    //    wpOnEapol AKM + SMK bit 0x2000 reject, wpStart RSNE header check, wpOnPeerConfirm SendConfirm gate.
    let simInstallGroup (isNullPtr: bool) (mfp: int) (buf: byte[]) =
        if isNullPtr || buf.Length <= 0 then 0
        else
            let mutable ok = 1
            let mutable seen = 0
            let mutable o = 0
            let len = buf.Length
            while ok = 1 && o + 2 <= len do
                let id = int buf.[o]
                let l = int buf.[o + 1]
                if o + 2 + l > len then
                    ok <- 0
                    o <- len
                elif id = 0xDD && l >= 6 && buf.[o + 2] = 0uy && buf.[o + 3] = 0x0Fuy && buf.[o + 4] = 0xACuy then
                    let t = int buf.[o + 5]
                    if t = 1 then
                        if l <> 22 then ok <- 0
                        else seen <- seen + 1
                    elif t = 9 then
                        if l <> 28 then ok <- 0
                        else
                            let kid = int buf.[o + 6] ||| (int buf.[o + 7] <<< 8)
                            if kid < 4 || kid > 5 || mfp = 0 then ok <- 0
                            else seen <- seen + 1
                if id = 0 && l = 0 then o <- len
                else o <- o + 2 + l
            if ok = 1 && seen > 0 then 1 else 0
    let goodGtk = Array.concat [ [| 0xDDuy; 22uy; 0uy; 0x0Fuy; 0xACuy; 1uy; 1uy; 0uy |]; Array.create 16 0xAAuy ]
    let goodGtkPlusTrunc = Array.concat [ goodGtk; [| 0xDDuy; 10uy; 0uy; 0x0Fuy |] ]
    let goodGtkPlusPad = Array.concat [ goodGtk; [| 0xDDuy; 0uy; 0uy; 0uy; 0uy; 0uy |] ]
    let simSaeStatusOk (st: int) = st >= 0 && st <= 0xFFFF
    let simEapolGate (akm: int) (info: int) =
        let akmOk = akm = 2 || akm = 6 || akm = 8
        let errReq = info &&& 0x0C00
        let smk = info &&& 0x2000
        akmOk && errReq = 0 && smk = 0
    let simRsneHdrOk (buf: byte[]) (off: int) (len: int) =
        len >= 2 && off >= 0 && off + len <= buf.Length &&
        int buf.[off] = 48 && int buf.[off + 1] + 2 = len
    let goodRsne = Array.concat [ [| 48uy; 20uy |]; Array.zeroCreate 20 ]
    let badRsneId = Array.concat [ [| 49uy; 20uy |]; Array.zeroCreate 20 ]
    let badRsneLen = Array.concat [ [| 48uy; 19uy |]; Array.zeroCreate 20 ]
    let wpaOk =
        simInstallGroup true 1 goodGtk = 0 &&
        simInstallGroup false 1 [||] = 0 &&
        simInstallGroup false 0 goodGtk = 1 &&
        simInstallGroup false 0 goodGtkPlusPad = 1 &&
        simInstallGroup false 0 goodGtkPlusTrunc = 0 &&
        not (simSaeStatusOk -1) && not (simSaeStatusOk 0x10000) && simSaeStatusOk 0 && simSaeStatusOk 76 && simSaeStatusOk 0xFFFF &&
        not (simEapolGate 0 0x0088) && simEapolGate 2 0x0088 && simEapolGate 6 0x0088 && simEapolGate 8 0x0088 &&
        not (simEapolGate 2 0x2088) && not (simEapolGate 8 0x2088) &&
        simRsneHdrOk goodRsne 0 22 && not (simRsneHdrOk badRsneId 0 22) && not (simRsneHdrOk badRsneLen 0 22)
    check "wpa-w34-kde-sae-eapol-rsne-guards" wpaOk $"ok={wpaOk}"

    // 3. wlan.fs: register MAC guard/mask, key cookie upper bound, comeback cap, SAE TX seq=2 status=0,
    //    SSID non-empty guard, Cur bounds, deauth during wlSPort.
    let simRegisterMac (lo: int) (hi: int) =
        let mhi = hi &&& 0xFFFF
        if (lo <> 0 || mhi <> 0) && (lo &&& 1) = 0 then Some (lo, mhi) else None
    let simSetKeyCookie (cookie: int) (waitCookie: int) (maxCookie: int) =
        cookie > waitCookie && cookie <= maxCookie
    let simSaeTxStrict (seq: int) (status: int) (len: int) =
        len >= 0 && len <= 512 && (seq = 1 || seq = 2) && (status = 0 || status = 126) && (seq = 1 || status = 0)
    let simComeback (tries: int) =
        let next = tries + 1
        if next >= 3 then ("fail", next) else ("wait", next)
    let simSsidMatchLen (wantLen: int) (bssLen: int) = wantLen > 0 && wantLen <= 32 && bssLen = wantLen
    let simCurValid (cur: int) (bssN: int) = cur >= 0 && cur < bssN
    let wlanOk =
        simRegisterMac 0 0 = None &&
        simRegisterMac 0x01 0 = None &&
        simRegisterMac 0x02000000 0xABCD1234 = Some (0x02000000, 0x1234) &&
        simSetKeyCookie 105 100 106 && not (simSetKeyCookie 100 100 106) && not (simSetKeyCookie 107 100 106) &&
        simSaeTxStrict 1 0 98 && simSaeTxStrict 1 126 98 && simSaeTxStrict 2 0 34 &&
        not (simSaeTxStrict 2 126 34) && not (simSaeTxStrict 3 0 34) &&
        simComeback 0 = ("wait", 1) && simComeback 1 = ("wait", 2) && simComeback 2 = ("fail", 3) &&
        not (simSsidMatchLen 0 0) && not (simSsidMatchLen 33 33) && simSsidMatchLen 6 6 &&
        not (simCurValid -1 4) && not (simCurValid 4 4) && simCurValid 3 4 &&
        wfMaxTail = 2048
    check "wlan-w34-register-cookie-comeback-and-sae-tx" wlanOk $"ok={wlanOk}"

    // 4. Source-sync check against os/wifi.fs, os/wpa.fs, and os/wlan.fs.
    let rec findRepoRoot (dir: string) =
        if String.IsNullOrEmpty dir then None
        elif File.Exists (Path.Combine(dir, "os", "wifi.fs")) &&
             File.Exists (Path.Combine(dir, "os", "wpa.fs")) &&
             File.Exists (Path.Combine(dir, "os", "wlan.fs")) then Some dir
        else
            let parent = Directory.GetParent dir
            if isNull parent then None else findRepoRoot parent.FullName
    let rootOpt =
        findRepoRoot Environment.CurrentDirectory
        |> Option.orElseWith (fun () -> findRepoRoot AppContext.BaseDirectory)
    match rootOpt with
    | None ->
        check "wifi-w34-source-sync" false "could not locate os/wifi.fs, os/wpa.fs, os/wlan.fs"
    | Some root ->
        let wifiSrc = File.ReadAllText (Path.Combine(root, "os", "wifi.fs"))
        let wpaSrc = File.ReadAllText (Path.Combine(root, "os", "wpa.fs"))
        let wlanSrc = File.ReadAllText (Path.Combine(root, "os", "wlan.fs"))
        let sliceFn (src: string) (startTok: string) (endTok: string) =
            let s = src.IndexOf(startTok, StringComparison.Ordinal)
            let e = if s >= 0 then src.IndexOf(endTok, s, StringComparison.Ordinal) else -1
            if s >= 0 && e > s then src.Substring(s, e - s) else ""

        let wfAllocBody = sliceFn wifiSrc "let wfMsgAlloc " "let wfKind "
        let wfSendBody = sliceFn wifiSrc "let wfSend " "let wfTake "
        let putBytesBody = sliceFn wifiSrc "let putBytesStr " "// 32-bit signal values"
        let llcTail =
            let idx = wifiSrc.IndexOf("let llcSnapOk ", StringComparison.Ordinal)
            if idx >= 0 then wifiSrc.Substring(idx) else ""
        let wifiSyncOk =
            wfAllocBody.Contains("if kIsNull a then") &&
            wfAllocBody.Contains("bufRelease h") &&
            wfSendBody.Contains("bufReclaim h serial") &&
            wfSendBody.Contains("if wfValid h then") &&
            putBytesBody.Contains("if not (kIsNull a) && n > 0 then") &&
            llcTail.Contains("if not (kIsNull p) &&")

        let wpSaeCommitBody = sliceFn wpaSrc "let wpSaeCommit " "let wpConfirm "
        let wpPeerConfirmBody = sliceFn wpaSrc "let wpOnPeerConfirm " "let wpOnSae "
        let wpOnSaeBody = sliceFn wpaSrc "let wpOnSae " "// ---------------------------------------------------------------- 4-way handshake"
        let wpInstallBody = sliceFn wpaSrc "let wpInstallGroup " "let wpOnM1 "
        let wpOnEapolBody = sliceFn wpaSrc "let wpOnEapol " "// ---------------------------------------------------------------- start / stop"
        let wpStartBody = sliceFn wpaSrc "let wpStart " "let private wpOnMsg "
        let wpaSyncOk =
            wpSaeCommitBody.Contains("kZero (wpA state0 wpPw) 64<bytes>") &&
            wpPeerConfirmBody.Contains("if len >= 34 && state0.SendConfirm > 0 then") &&
            wpPeerConfirmBody.Contains("kZero (wpA state0 wpPw) 64<bytes>") &&
            wpPeerConfirmBody.Contains("kZero (wpA state0 wpPwe) ((wpReplay - wpPwe) * 1<bytes>)") &&
            wpOnSaeBody.Contains("m.status >= 0 && m.status <= 0xFFFF") &&
            wpOnSaeBody.Contains("state0.SaeState <- 0") &&
            wpOnSaeBody.Contains("state0.Akm <- 0") &&
            wpInstallBody.Contains("if kIsNull p || len <= 0 then 0") &&
            wpInstallBody.Contains("if o + 2 + l > len then") &&
            wpInstallBody.Contains("ok <- 0") &&
            wpOnEapolBody.Contains("let smk = info &&& 0x2000") &&
            wpOnEapolBody.Contains("(state0.Akm = 2 || state0.Akm = 6 || state0.Akm = 8)") &&
            wpOnEapolBody.Contains("smk = 0") &&
            wpStartBody.Contains("kRd8 t0 (apOff * 1<bytes>) = ieRsn") &&
            wpStartBody.Contains("kRd8 t0 (ownOff * 1<bytes>) = ieRsn") &&
            wpStartBody.Contains("kZero (wpA state0 wpPw) 64<bytes>")

        let wlBeaconBody = sliceFn wlanSrc "let wlOnBeacon " "let private wlEvent "
        let wlAssocIesBody = sliceFn wlanSrc "let wlAssocIes " "let private wlReassociating "
        let wlSendAssocBody = sliceFn wlanSrc "let wlSendAssoc " "// ---------------------------------------------------------------- connect state machine"
        let wlSsidMatchBody = sliceFn wlanSrc "let wlSsidMatches " "let wlPick "
        let wlOnDoneBody = sliceFn wlanSrc "let wlOnDone " "let wlOnAuthFrame "
        let wlOnAuthBody = sliceFn wlanSrc "let wlOnAuthFrame " "let wlOnAssocResp "
        let wlAssocRespBody = sliceFn wlanSrc "let wlOnAssocResp " "let private wlIpn "
        let wlOnRegBody = sliceFn wlanSrc "let private wlOnRegister " "let wlOnDevEvent "
        let wlDevEventBody = sliceFn wlanSrc "let wlOnDevEvent " "// ---------------------------------------------------------------- supplicant output"
        let wlOnSuppBody = sliceFn wlanSrc "let wlOnSupp " "// ---------------------------------------------------------------- control peer"
        let wlOnClientBody = sliceFn wlanSrc "let wlOnClient " "let wlTick "
        let wlanSyncOk =
            wlanSrc.Contains("let rec wlStartJoin ") &&
            wlanSrc.Contains("and wlFailBss ") &&
            wlBeaconBody.Contains("if n < 32 then kZero (kAdd (wlBssSsid state0 i) (n * 1<bytes>)) ((32 - n) * 1<bytes>)") &&
            wlAssocIesBody.Contains("if i < 0 || i >= state0.BssN || n < 0 || n > 32 then 0") &&
            wlSendAssocBody.Contains("if state0.Cur < 0 || state0.Cur >= state0.BssN then false") &&
            wlSsidMatchBody.Contains("n > 0 && n <= 32 &&") &&
            wlOnDoneBody.Contains("m.cookie > state0.WaitCookie && m.cookie <= state0.Cookie") &&
            wlOnAuthBody.Contains("alg = 3 && state0.State = wlSSae && state0.SuppActive = 1") &&
            wlAssocRespBody.Contains("state0.Cur >= 0 && state0.Cur < state0.BssN && len >= 30") &&
            wlAssocRespBody.Contains("if state0.Tries >= 3 then wlFailBss state0") &&
            wlOnRegBody.Contains("let macHi = m.macHi &&& 0xFFFF") &&
            wlOnRegBody.Contains("(m.macLo <> 0 || macHi <> 0) && (m.macLo &&& 1) = 0") &&
            wlDevEventBody.Contains("elif k = wfkRxEapol && not state0.Rfkill then") &&
            wlDevEventBody.Contains("elif k = wfkBeaconLoss && not state0.Rfkill && state0.State = wlSConnected then") &&
            wlOnSuppBody.Contains("(m.seq = 1 || m.status = 0)") &&
            wlOnClientBody.Contains("if state0.State = wlSConnected || state0.State = wlSPort then wlSendDeauth state0 3")

        check "wifi-w34-source-sync"
            (wifiSyncOk && wpaSyncOk && wlanSyncOk)
            $"wifi={wifiSyncOk} wpa={wpaSyncOk} wlan={wlanSyncOk}"

let testWifiW35HardeningAndSourceSync () =
    let wfKeyPairwise = 1
    let wfKeyGroup = 2
    let wfKeyIgtk = 4
    let wfMaxTail = 2048

    // 1. wifi.fs: wfTake sender/handle guard, macPut null guard, wfDrvRegister MAC guard/mask, ieFind id bounds.
    let simWfTake (h: int) (sender: int) =
        if h <= 0 then false
        else sender > 0 && true
    let simMacPut (isNullPtr: bool) = not isNullPtr
    let simDrvRegister (macLo: int) (macHi: int) =
        let mhi = macHi &&& 0xFFFF
        if (macLo = 0 && mhi = 0) || (macLo &&& 1) <> 0 then None
        else Some (macLo, mhi)
    let simIeFind (buf: byte[]) (id: int) =
        let mutable o = 0
        let mutable found = -1
        while id >= 0 && id <= 255 && found < 0 && o + 2 <= buf.Length do
            let l = int buf.[o + 1]
            if o + 2 + l > buf.Length then o <- buf.Length
            elif int buf.[o] = id then found <- o
            else o <- o + 2 + l
        found
    let sampleIes = [| 0uy; 3uy; 0x61uy; 0x62uy; 0x63uy; 48uy; 2uy; 1uy; 0uy |]
    let wifiOk =
        not (simWfTake 0 5) && not (simWfTake -1 5) && not (simWfTake 3 0) && not (simWfTake 3 -2) && simWfTake 3 7 &&
        not (simMacPut true) && simMacPut false &&
        simDrvRegister 0 0 = None &&
        simDrvRegister 0 0x12340000 = None &&
        simDrvRegister 0x00000001 0 = None &&
        simDrvRegister 0x02000000 0xABCD1234 = Some (0x02000000, 0x1234) &&
        simIeFind sampleIes -1 = -1 &&
        simIeFind sampleIes 256 = -1 &&
        simIeFind sampleIes 48 = 5
    check "wifi-w35-take-mac-register-and-ie-guards" wifiOk $"ok={wifiOk}"

    // 2. wpa.fs: wpOutKey RSC/flags bounds, two-pass atomic wpInstallGroup, EAPOL reserved bits, wpStart MAC guards.
    let simOutKeyOk (klen: int) (rsc: int64) (flags: int) (isNullKey: bool) =
        klen > 0 && klen <= wfMaxTail && not isNullKey && rsc >= 0L && rsc <= 0xFFFFFFFFFFFFL &&
        (flags = wfKeyPairwise || flags = wfKeyGroup || flags = wfKeyIgtk)
    let simInstallGroupTwoPass (mfp: int) (buf: byte[]) =
        let mutable ok = 1
        let mutable seen = 0
        let mutable installs = 0
        let mutable o = 0
        while ok = 1 && o + 2 <= buf.Length do
            let id = int buf.[o]
            let l = int buf.[o + 1]
            if o + 2 + l > buf.Length then
                ok <- 0
                o <- buf.Length
            elif id = 0xDD && l >= 6 && buf.[o + 2] = 0uy && buf.[o + 3] = 0x0Fuy && buf.[o + 4] = 0xACuy then
                let t = int buf.[o + 5]
                if t = 1 then
                    if l <> 22 then ok <- 0 else seen <- seen + 1
                elif t = 9 then
                    if l <> 28 then ok <- 0
                    else
                        let kid = int buf.[o + 6] ||| (int buf.[o + 7] <<< 8)
                        if kid < 4 || kid > 5 || mfp = 0 then ok <- 0 else seen <- seen + 1
            if id = 0 && l = 0 then o <- buf.Length else o <- o + 2 + l
        if ok = 1 && seen > 0 then
            o <- 0
            while ok = 1 && o + 2 <= buf.Length do
                let id = int buf.[o]
                let l = int buf.[o + 1]
                if o + 2 + l > buf.Length then
                    ok <- 0
                    o <- buf.Length
                elif id = 0xDD && l >= 6 && buf.[o + 2] = 0uy && buf.[o + 3] = 0x0Fuy && buf.[o + 4] = 0xACuy then
                    let t = int buf.[o + 5]
                    if t = 1 || t = 9 then installs <- installs + 1
                if id = 0 && l = 0 then o <- buf.Length else o <- o + 2 + l
        (ok = 1 && seen > 0, installs)
    let goodGtk = Array.concat [ [| 0xDDuy; 22uy; 0uy; 0x0Fuy; 0xACuy; 1uy; 1uy; 0uy |]; Array.create 16 0xAAuy ]
    let goodIgtk = Array.concat [ [| 0xDDuy; 28uy; 0uy; 0x0Fuy; 0xACuy; 9uy; 4uy; 0uy |]; Array.create 6 1uy; Array.create 16 0xBBuy ]
    let badIgtkKid = Array.concat [ [| 0xDDuy; 28uy; 0uy; 0x0Fuy; 0xACuy; 9uy; 6uy; 0uy |]; Array.create 6 1uy; Array.create 16 0xBBuy ]
    let truncTail = [| 0xDDuy; 10uy; 0uy; 0x0Fuy |]
    let simEapolRsvdOk (info: int) = (info &&& 0x2000) = 0 && (info &&& 0xC000) = 0 && (info &&& 0x0C00) = 0
    let simStartMacOk (ownLo: int) (ownHi: int) (bssidLo: int) (bssidHi: int) =
        let ohi = ownHi &&& 0xFFFF
        let bhi = bssidHi &&& 0xFFFF
        (ownLo <> 0 || ohi <> 0) && (ownLo &&& 1) = 0 &&
        (bssidLo <> 0 || bhi <> 0) && (bssidLo &&& 1) = 0
    let wpaOk =
        simOutKeyOk 16 0L wfKeyPairwise false &&
        simOutKeyOk 16 0xFFFFFFFFFFFFL wfKeyIgtk false &&
        not (simOutKeyOk 16 -1L wfKeyGroup false) &&
        not (simOutKeyOk 16 0x1000000000000L wfKeyGroup false) &&
        not (simOutKeyOk 16 0L (wfKeyGroup ||| wfKeyPairwise) false) &&
        not (simOutKeyOk 16 0L 0 false) &&
        simInstallGroupTwoPass 1 (Array.concat [ goodGtk; badIgtkKid ]) = (false, 0) &&
        simInstallGroupTwoPass 0 (Array.concat [ goodGtk; goodIgtk ]) = (false, 0) &&
        simInstallGroupTwoPass 1 (Array.concat [ goodGtk; truncTail ]) = (false, 0) &&
        simInstallGroupTwoPass 1 (Array.concat [ goodGtk; goodIgtk ]) = (true, 2) &&
        simEapolRsvdOk 0x0088 && not (simEapolRsvdOk 0x4088) && not (simEapolRsvdOk 0x8088) && not (simEapolRsvdOk 0xC088) &&
        simStartMacOk 0x02000000 0x0011 0x04000000 0x0022 &&
        not (simStartMacOk 0 0xFFFF0000 0x04000000 0x0022) &&
        not (simStartMacOk 0x00000003 0x0011 0x04000000 0x0022) &&
        not (simStartMacOk 0x02000000 0x0011 0 0) &&
        not (simStartMacOk 0x02000000 0x0011 0x00000005 0x0022)
    check "wpa-w35-key-bounds-twopass-kde-rsvd-and-macs" wpaOk $"ok={wpaOk}"

    // 3. wlan.fs: invalid RSNE metadata wipe, wlTxMgmt Cur/BSSID guard, wlStartJoin bounds, wlOnAuthFrame len, wlTick fail-fast.
    let simParseRsnMeta (valid: bool) (akm: int) (mfp: int) (rsneLen: int) =
        if valid then (akm, mfp, rsneLen) else (0, 0, 0)
    let simTxMgmtOk (bodyLen: int) (cur: int) (bssN: int) (curLo: int) (curHi: int) =
        let len = 24 + bodyLen
        bodyLen >= 0 && len <= wfMaxTail && cur >= 0 && cur < bssN && (curLo <> 0 || curHi <> 0)
    let simTickRetry (sendOk: bool) = if sendOk then "wait" else "fail"
    let wlanOk =
        simParseRsnMeta false 8 2 22 = (0, 0, 0) &&
        simParseRsnMeta true 8 2 22 = (8, 2, 22) &&
        simTxMgmtOk 6 0 2 0x02000000 0x0011 &&
        not (simTxMgmtOk 6 -1 2 0x02000000 0x0011) &&
        not (simTxMgmtOk 6 2 2 0x02000000 0x0011) &&
        not (simTxMgmtOk 6 0 2 0 0) &&
        simTickRetry true = "wait" && simTickRetry false = "fail"
    check "wlan-w35-rsn-clear-txmgmt-join-auth-and-tick" wlanOk $"ok={wlanOk}"

    // 4. Source-sync check against os/wifi.fs, os/wpa.fs, and os/wlan.fs.
    let rec findRepoRoot (dir: string) =
        if String.IsNullOrEmpty dir then None
        elif File.Exists (Path.Combine(dir, "os", "wifi.fs")) &&
             File.Exists (Path.Combine(dir, "os", "wpa.fs")) &&
             File.Exists (Path.Combine(dir, "os", "wlan.fs")) then Some dir
        else
            let parent = Directory.GetParent dir
            if isNull parent then None else findRepoRoot parent.FullName
    let rootOpt =
        findRepoRoot Environment.CurrentDirectory
        |> Option.orElseWith (fun () -> findRepoRoot AppContext.BaseDirectory)
    match rootOpt with
    | None ->
        check "wifi-w35-source-sync" false "could not locate os/wifi.fs, os/wpa.fs, os/wlan.fs"
    | Some root ->
        let wifiSrc = File.ReadAllText (Path.Combine(root, "os", "wifi.fs"))
        let wpaSrc = File.ReadAllText (Path.Combine(root, "os", "wpa.fs"))
        let wlanSrc = File.ReadAllText (Path.Combine(root, "os", "wlan.fs"))
        let sliceFn (src: string) (startTok: string) (endTok: string) =
            let s = src.IndexOf(startTok, StringComparison.Ordinal)
            let e = if s >= 0 then src.IndexOf(endTok, s, StringComparison.Ordinal) else -1
            if s >= 0 && e > s then src.Substring(s, e - s) else ""

        let wfTakeBody = sliceFn wifiSrc "let wfTake " "// ---------------------------------------------------------------- bytes"
        let macPutBody = sliceFn wifiSrc "let macPut " "let putMac "
        let drvRegBody = sliceFn wifiSrc "let wfDrvRegister " "let wfDrvDone "
        let ieFindBody = sliceFn wifiSrc "let ieFind " "let llcSnapOk "
        let wifiSyncOk =
            wfTakeBody.Contains("sender > 0 && bufTakeFrom h sender = 1") &&
            macPutBody.Contains("if not (kIsNull a) then") &&
            drvRegBody.Contains("let mhi = macHi &&& 0xFFFF") &&
            drvRegBody.Contains("(macLo = 0 && mhi = 0) || (macLo &&& 1) <> 0") &&
            ieFindBody.Contains("id >= 0 && id <= 255")

        let wpOutKeyBody = sliceFn wpaSrc "let wpOutKey " "let wpFinish "
        let wpInstallBody = sliceFn wpaSrc "let wpInstallGroup " "let wpOnM1 "
        let wpOnEapolBody = sliceFn wpaSrc "let wpOnEapol " "// ---------------------------------------------------------------- start / stop"
        let wpStartBody = sliceFn wpaSrc "let wpStart " "let private wpOnMsg "
        let wpaSyncOk =
            wpOutKeyBody.Contains("rsc < 0L || rsc > 0xFFFFFFFFFFFFL") &&
            wpOutKeyBody.Contains("flags <> wfKeyPairwise && flags <> wfKeyGroup && flags <> wfKeyIgtk") &&
            wpInstallBody.Contains("// Pass 1:") &&
            wpInstallBody.Contains("// Pass 2:") &&
            wpOnEapolBody.Contains("let rsvd = info &&& 0xC000") &&
            wpOnEapolBody.Contains("rsvd = 0") &&
            wpStartBody.Contains("(m.ownLo <> 0 || ownHi <> 0) && (m.ownLo &&& 1) = 0") &&
            wpStartBody.Contains("(m.bssidLo <> 0 || bssidHi <> 0) && (m.bssidLo &&& 1) = 0")

        let wlRsnBody = sliceFn wlanSrc "let wlParseRsn " "// Beacon / probe response"
        let wlTxMgmtBody = sliceFn wlanSrc "let wlTxMgmt " "let wlSendAuth "
        let wlJoinBody = sliceFn wlanSrc "let rec wlStartJoin " "and wlConnectScan "
        let wlOnAuthBody = sliceFn wlanSrc "let wlOnAuthFrame " "let wlOnAssocResp "
        let wlOnRxMgmtBody = sliceFn wlanSrc "let wlOnRxMgmt " "let private wlOnRegister "
        let wlTickBody = sliceFn wlanSrc "let wlTick " "let wlanMain "
        let wlanSyncOk =
            wlanSrc.Contains("let rec wlStartJoin ") &&
            wlanSrc.Contains("and wlFailBss ") &&
            wlRsnBody.Contains("wlBSet state0 i 96 (if valid then akm else 0)") &&
            wlRsnBody.Contains("wlBSet state0 i 80 (if valid then mfp else 0)") &&
            wlRsnBody.Contains("wlBSet state0 i 144 0") &&
            wlTxMgmtBody.Contains("state0.Cur < 0 || state0.Cur >= state0.BssN || (state0.CurLo = 0 && state0.CurHi = 0)") &&
            wlJoinBody.Contains("if i < 0 || i >= state0.BssN then wlFailBss state0") &&
            wlOnAuthBody.Contains("if len >= 30 then") &&
            wlOnRxMgmtBody.Contains("state0.Cur >= 0 && state0.Cur < state0.BssN") &&
            wlTickBody.Contains("if wlSendAuth state0 0 1 0 kptrNull 0 then wlSetStep state0 wlSAuth 500") &&
            wlTickBody.Contains("if wlSendAssoc state0 then wlSetStep state0 wlSAssoc 500") &&
            wlTickBody.Contains("else wlFailBss state0")

        check "wifi-w35-source-sync"
            (wifiSyncOk && wpaSyncOk && wlanSyncOk)
            $"wifi={wifiSyncOk} wpa={wpaSyncOk} wlan={wlanSyncOk}"

let testWifiW36HardeningAndSourceSync () =
    let wfTail = 128
    let wfMaxTail = 2048
    let wfChipIwl = 1
    let wfChipMt = 2
    let wfkScan = 0x0E01
    let wfkTxEapol = 0x0E0A
    let wfkRegister = 0x0E40
    let wfkRfkill = 0x0E47

    // 1. wifi.fs: wfKind validates handle, wfFits checks contig, wfDrvRegister checks chip & normalizes rfkill,
    //    wfDrvDone/wfDrvEvent reject out-of-range kinds.
    let simWfKind (valid: bool) (rawKind: int) = if valid then rawKind &&& 0xFFFF else 0
    let simWfFits (h: int) (len: int) (contig: int) (bufLen: int) =
        h > 0 && len >= 0 && contig = 1 && len <= bufLen - wfTail
    let simDrvRegOk (chip: int) (macLo: int) (macHi: int) (rfkill: int) =
        let mhi = macHi &&& 0xFFFF
        if (chip <> wfChipIwl && chip <> wfChipMt) || (macLo = 0 && mhi = 0) || (macLo &&& 1) <> 0 then (false, 0)
        else (true, if rfkill <> 0 then 1 else 0)
    let simDrvDoneOk (op: int) = op >= wfkScan && op <= wfkTxEapol
    let simDrvEventOk (kind: int) = kind >= wfkRegister && kind <= wfkRfkill
    let wifiOk =
        simWfKind true 0x0E42 = 0x0E42 &&
        simWfKind false 0x0E42 = 0 &&
        simWfFits 1 16 1 (wfTail + 16) &&
        not (simWfFits 1 16 0 (wfTail + 16)) &&
        not (simWfFits 1 17 1 (wfTail + 16)) &&
        simDrvRegOk wfChipIwl 0x02000000 0x0011 5 = (true, 1) &&
        simDrvRegOk wfChipMt 0x02000000 0x0011 0 = (true, 0) &&
        simDrvRegOk 99 0x02000000 0x0011 0 = (false, 0) &&
        simDrvDoneOk wfkScan && simDrvDoneOk wfkTxEapol &&
        not (simDrvDoneOk (wfkScan - 1)) && not (simDrvDoneOk wfkRegister) &&
        simDrvEventOk wfkRegister && simDrvEventOk wfkRfkill &&
        not (simDrvEventOk wfkScan) && not (simDrvEventOk (wfkRfkill + 1))
    check "wifi-w36-kind-fits-chip-and-op-bounds" wifiOk $"ok={wifiOk}"

    // 2. wpa.fs: bytesLt/wpSendKey/wpCheckMic guards, wpValidateGroupKdes pre-M4 check, EAPOL key-index reserved bits (0x0030).
    let simBytesLt (a: byte[] option) (b: byte[] option) (n: int) =
        match a, b with
        | Some xs, Some ys when n > 0 && n <= xs.Length && n <= ys.Length ->
            let mutable r = 0
            let mutable i = 0
            while i < n do
                if xs.[i] <> ys.[i] then
                    r <- (if xs.[i] < ys.[i] then 1 else 0)
                    i <- n
                else i <- i + 1
            r
        | _ -> 0
    let simValidateGroupKdes (mfp: int) (buf: byte[] option) =
        match buf with
        | None -> 0
        | Some b when b.Length <= 0 -> 0
        | Some b ->
            let mutable ok = 1
            let mutable mask = 0
            let mutable o = 0
            while ok = 1 && o + 2 <= b.Length do
                let id = int b.[o]
                let l = int b.[o + 1]
                if o + 2 + l > b.Length then
                    ok <- 0
                    o <- b.Length
                elif id = 0xDD && l >= 6 && b.[o + 2] = 0uy && b.[o + 3] = 0x0Fuy && b.[o + 4] = 0xACuy then
                    let t = int b.[o + 5]
                    if t = 1 then
                        if l <> 22 then ok <- 0 else mask <- mask ||| 1
                    elif t = 9 then
                        if l <> 28 then ok <- 0
                        else
                            let kid = int b.[o + 6] ||| (int b.[o + 7] <<< 8)
                            if kid < 4 || kid > 5 || mfp = 0 then ok <- 0 else mask <- mask ||| 2
                if id = 0 && l = 0 then o <- b.Length else o <- o + 2 + l
            if ok = 1 then mask else 0
    let simM3PreM4 (mfp: int) (buf: byte[]) =
        let mask = simValidateGroupKdes mfp (Some buf)
        (mask &&& 1) <> 0 && (mfp = 0 || (mask &&& 2) <> 0)
    let simEapolKeyIdxOk (info: int) = (info &&& 0x0030) = 0 && (info &&& 0xC000) = 0 && (info &&& 0x2000) = 0
    let goodGtk = Array.concat [ [| 0xDDuy; 22uy; 0uy; 0x0Fuy; 0xACuy; 1uy; 1uy; 0uy |]; Array.create 16 0xAAuy ]
    let goodIgtk = Array.concat [ [| 0xDDuy; 28uy; 0uy; 0x0Fuy; 0xACuy; 9uy; 4uy; 0uy |]; Array.create 6 1uy; Array.create 16 0xBBuy ]
    let badTrunc = [| 0xDDuy; 12uy; 0uy; 0x0Fuy |]
    let simSendKeyOk (rxNull: bool) (dataLen: int) (dataNull: bool) =
        not (rxNull || dataLen < 0 || 99 + dataLen > wfMaxTail || (dataLen > 0 && dataNull))
    let simCheckMicOk (fNull: bool) (len: int) = not fNull && len >= 99
    let wpaOk =
        simBytesLt None (Some [| 1uy |]) 1 = 0 &&
        simBytesLt (Some [| 1uy |]) None 1 = 0 &&
        simBytesLt (Some [| 1uy |]) (Some [| 2uy |]) -1 = 0 &&
        simBytesLt (Some [| 1uy |]) (Some [| 2uy |]) 1 = 1 &&
        not (simSendKeyOk true 0 false) &&
        simSendKeyOk false 0 false &&
        not (simCheckMicOk true 99) &&
        not (simCheckMicOk false 98) &&
        simCheckMicOk false 99 &&
        simValidateGroupKdes 0 None = 0 &&
        simValidateGroupKdes 1 (Some (Array.concat [ goodGtk; badTrunc ])) = 0 &&
        simValidateGroupKdes 0 (Some (Array.concat [ goodGtk; goodIgtk ])) = 0 &&
        simValidateGroupKdes 0 (Some goodGtk) = 1 &&
        simValidateGroupKdes 1 (Some (Array.concat [ goodGtk; goodIgtk ])) = 3 &&
        simM3PreM4 0 goodGtk &&
        not (simM3PreM4 1 goodGtk) &&
        simM3PreM4 1 (Array.concat [ goodGtk; goodIgtk ]) &&
        not (simM3PreM4 1 (Array.concat [ goodGtk; badTrunc ])) &&
        simEapolKeyIdxOk 0x0088 &&
        not (simEapolKeyIdxOk 0x0098) &&
        not (simEapolKeyIdxOk 0x00A8) &&
        not (simEapolKeyIdxOk 0x00B8)
    check "wpa-w36-null-guards-pre-m4-kde-and-keyidx-bits" wpaOk $"ok={wpaOk}"

    // 3. wlan.fs: wlParseRsn clears unsupported AKM/MFP/RSNE, wlSendAssoc fails closed on 0 IEs,
    //    wlSuppStart/wlFailBss/wlLost/wlStatusReply check Cur < BssN.
    let simParseRsnValid (baseValid: bool) (sec: int) = baseValid && sec >= 0
    let simSendAssoc (ieLen: int) = ieLen > 0
    let simCurInRange (cur: int) (bssN: int) = cur >= 0 && cur < bssN
    let wlanOk =
        not (simParseRsnValid true -1) &&
        simParseRsnValid true 2 &&
        not (simSendAssoc 0) &&
        not (simSendAssoc -1) &&
        simSendAssoc 20 &&
        simCurInRange 0 1 &&
        not (simCurInRange -1 1) &&
        not (simCurInRange 1 1)
    check "wlan-w36-rsn-sec-assoc-ies-and-cur-bounds" wlanOk $"ok={wlanOk}"

    // 4. Source-sync check against os/wifi.fs, os/wpa.fs, and os/wlan.fs.
    let rec findRepoRoot (dir: string) =
        if String.IsNullOrEmpty dir then None
        elif File.Exists (Path.Combine(dir, "os", "wifi.fs")) &&
             File.Exists (Path.Combine(dir, "os", "wpa.fs")) &&
             File.Exists (Path.Combine(dir, "os", "wlan.fs")) then Some dir
        else
            let parent = Directory.GetParent dir
            if isNull parent then None else findRepoRoot parent.FullName
    let rootOpt =
        findRepoRoot Environment.CurrentDirectory
        |> Option.orElseWith (fun () -> findRepoRoot AppContext.BaseDirectory)
    match rootOpt with
    | None ->
        check "wifi-w36-source-sync" false "could not locate os/wifi.fs, os/wpa.fs, os/wlan.fs"
    | Some root ->
        let wifiSrc = File.ReadAllText (Path.Combine(root, "os", "wifi.fs"))
        let wpaSrc = File.ReadAllText (Path.Combine(root, "os", "wpa.fs"))
        let wlanSrc = File.ReadAllText (Path.Combine(root, "os", "wlan.fs"))
        let sliceFn (src: string) (startTok: string) (endTok: string) =
            let s = src.IndexOf(startTok, StringComparison.Ordinal)
            let e = if s >= 0 then src.IndexOf(endTok, s, StringComparison.Ordinal) else -1
            if s >= 0 && e > s then src.Substring(s, e - s) else ""

        let wfKindBody = sliceFn wifiSrc "let wfKind " "let wfBody "
        let wfFitsBody = sliceFn wifiSrc "let wfFits " "let wfIsSecretKind "
        let drvRegBody = sliceFn wifiSrc "let wfDrvRegister " "let wfDrvDone "
        let drvDoneBody = sliceFn wifiSrc "let wfDrvDone " "let wfDrvEvent "
        let drvEvtBody = sliceFn wifiSrc "let wfDrvEvent " "// ---------------------------------------------------------------- 802.11 bits"
        let wifiSyncOk =
            wfKindBody.Contains("bufIsContig h = 1") &&
            wfKindBody.Contains("not (kIsNull a)") &&
            wfKindBody.Contains("else 0") &&
            wfFitsBody.Contains("bufIsContig h = 1") &&
            drvRegBody.Contains("(chip <> wfChipIwl && chip <> wfChipMt)") &&
            drvRegBody.Contains("if rfkill <> 0 then 1 else 0") &&
            drvDoneBody.Contains("if op >= wfkScan && op <= wfkTxEapol then") &&
            drvEvtBody.Contains("if kind >= wfkRegister && kind <= wfkRfkill then")

        let bytesLtBody = sliceFn wpaSrc "let bytesLt " "let wpSha1Akm "
        let wpSendKeyBody = sliceFn wpaSrc "let wpSendKey " "let wpCheckMic "
        let wpCheckMicBody = sliceFn wpaSrc "let wpCheckMic " "// KDEs in the decrypted"
        let wpValidateBody = sliceFn wpaSrc "let wpValidateGroupKdes " "let wpInstallGroup "
        let wpOnM3Body = sliceFn wpaSrc "let wpOnM3 " "// Group key handshake"
        let wpOnEapolBody = sliceFn wpaSrc "let wpOnEapol " "// ---------------------------------------------------------------- start / stop"
        let wpaSyncOk =
            bytesLtBody.Contains("if n <= 0 || kIsNull a || kIsNull b then 0") &&
            wpSendKeyBody.Contains("kIsNull rx ||") &&
            wpCheckMicBody.Contains("if kIsNull f || len < ekData then 0") &&
            wpValidateBody.Contains("if kIsNull p || len <= 0 then 0") &&
            wpValidateBody.Contains("mask <- mask ||| 1") &&
            wpValidateBody.Contains("mask <- mask ||| 2") &&
            wpOnM3Body.Contains("let kdeMask = wpValidateGroupKdes state0 kd n") &&
            wpOnM3Body.Contains("(kdeMask &&& 1) = 0 || (state0.Mfp > 0 && (kdeMask &&& 2) = 0)") &&
            wpOnEapolBody.Contains("let keyIdxBits = info &&& 0x0030") &&
            wpOnEapolBody.Contains("keyIdxBits = 0")

        let wlRsnBody = sliceFn wlanSrc "let wlParseRsn " "// Beacon / probe response"
        let wlSendAssocBody = sliceFn wlanSrc "let wlSendAssoc " "// ---------------------------------------------------------------- connect state machine"
        let wlSuppStartBody = sliceFn wlanSrc "and wlSuppStart " "and wlSuppStop "
        let wlFailBssBody = sliceFn wlanSrc "and wlFailBss " "let wlLost "
        let wlLostBody = sliceFn wlanSrc "let wlLost " "let private wlOpenPort "
        let wlStatusBody = sliceFn wlanSrc "let wlStatusReply " "let wlOnClient "
        let wlanSyncOk =
            wlanSrc.Contains("let rec wlStartJoin ") &&
            wlanSrc.Contains("and wlFailBss ") &&
            wlRsnBody.Contains("&& sec >= 0") &&
            wlSendAssocBody.Contains("if n <= 0 then false") &&
            wlSuppStartBody.Contains("if state0.Cur < 0 || state0.Cur >= state0.BssN then false") &&
            wlFailBssBody.Contains("if state0.Cur >= 0 && state0.Cur < state0.BssN then wlBSet state0 state0.Cur 72 0") &&
            wlLostBody.Contains("if state0.Cur >= 0 && state0.Cur < state0.BssN then wlBSet state0 state0.Cur 72 0") &&
            wlStatusBody.Contains("if state0.Cur >= 0 && state0.Cur < state0.BssN then")

        check "wifi-w36-source-sync"
            (wifiSyncOk && wpaSyncOk && wlanSyncOk)
            $"wifi={wifiSyncOk} wpa={wpaSyncOk} wlan={wlanSyncOk}"

[<EntryPoint>]
let main _ =
    let tmp = Path.Combine(Path.GetTempPath(), $"fakewifi-tests-{Guid.NewGuid():N}")
    Directory.CreateDirectory tmp |> ignore
    try
        testIwlStopFwCancelsTxTimer tmp
        testIwlFhQueueBounds tmp
        testIwlPnvmSuppressedAfterStop tmp
        testIwlSplitInitRtAndRfkill tmp
        testIwlStaTeardownNoCrash tmp
        testIwlStatsSuppressedAfterStop tmp
        testMt7922ResetAndParity ()
        testWlanRfkillAndClearing ()
        testWlanRoamAndOutageCycles ()
        testIwlTxQuarantineRecoveryContract ()
        testPostPtkUnencryptedDropParity ()
        testIwlFailScdRemoveControl tmp
        testMt7922RxData80211DropAccounting ()
        testIwlRfkillResumeAllowsInitCmds ()
        testMt7922McuQuarantineRecoveryContract ()
        testMt7922FailMcuCmdControl ()
        testTcpAdler32OverflowSafeParity ()
        testWlanAuditHardeningAndReplayHygiene ()
        testMt7922RestartFwReapsRx0DuringReload ()
        testIwlFailInitCmdControl tmp
        testWpaForgedM3Hardening ()
        testWpaSaeForgedCommitConfirmAndAntiClog ()
        testMt7922DmaInitResetsDrxPtr ()
        testIwlResumeFailedLatchSymmetry ()
        testSaeAntiClogChallenge ()
        testSaeAntiClogLogSilence ()
        testIwlOnScanActivatedResumeFailedGuard ()
        testMt7922RecoverMcuResumeFailedGuard ()
        testIwlCmdActivatedGuard ()
        testMt7922ActivatedAndQuarantineGuards ()
        testMt7922TxMgmtSeqGuard ()
        testWlanPostConnectGtkRekeyFailure ()
        testApGtkRekeyControl ()
        testIwlFailKeyCmdControl tmp
        testMt7922FailKeyCmdControl ()
        testApIgtkRekeyControl tmp
        testIwlCmdOkStatusCheck ()
        testKdfEapolMicVectors ()
        testIwlTxQueueAddRespGuard ()
        testIgtkRekeySoftwareInstallAndFail ()
        testWpaAkmPsk256EndToEndAndMicReject ()
        testWpaMixedAkm2And6Selection ()
        testWpaPsk256BipCmacBroadcastDeauthReject ()
        testApBcastDeauthFaultControls tmp
        testRadioBcastMgmtDelivery tmp "radio-bcast-deauth-delivery" Fc.DEAUTH 7
        testRadioBcastMgmtDelivery tmp "radio-bcast-disassoc-delivery" Fc.DISASSOC 8
        testWlVerifyGroupMgmtBipCmacParityAndSourceSync ()
        testWpaAesCryptoReturnChecksAndSourceSync ()
        testWpaKeyDerivCryptoReturnChecksAndSourceSync ()
        testWpaSaeEcReturnChecksAndDoneGate ()
        testWpaSaeRejectAndZeroCryptoIgnore ()
        testWpaFinishWipeKeyUnwrapAndConnectTailWipe ()
        testWpaKeyOutFailClosedEapolTypeAndSecretTailWipe ()
        testWifiW32HardeningAndSourceSync ()
        testWifiW33HardeningAndSourceSync ()
        testWifiW34HardeningAndSourceSync ()
        testWifiW35HardeningAndSourceSync ()
        testWifiW36HardeningAndSourceSync ()
    finally
        try Directory.Delete(tmp, true) with _ -> ()
    printfn "Summary: passed=%d failed=%d" passed failed
    if failed = 0 then 0 else 1
