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
    finally
        try Directory.Delete(tmp, true) with _ -> ()
    printfn "Summary: passed=%d failed=%d" passed failed
    if failed = 0 then 0 else 1
