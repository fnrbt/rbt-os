open System
open FakeAhci
open AhciRegs

let mutable private passed = 0
let mutable private failed = 0

let private check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let private checkEq (name: string) (actual: 'a) (expected: 'a) =
    if actual = expected then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected %A, got %A)" name expected actual

/// Sparse 64-bit guest RAM host supporting arbitrary >4 GiB regions and DMA fault injection.
type TestHost() =
    let regions = ResizeArray<uint64 * byte[]>()
    let irqEvents = ResizeArray<bool>()
    let mutable clockNs = 1000L
    let mutable failReadsFrom = Set.empty<uint64>
    let mutable failWritesTo = Set.empty<uint64>

    member _.AddRegion(baseAddr: uint64, size: int) : byte[] =
        let buf = Array.zeroCreate<byte> size
        regions.Add(baseAddr, buf)
        buf

    member _.IrqEvents = irqEvents
    member _.SetFailRead(addr: uint64) = failReadsFrom <- failReadsFrom.Add addr
    member _.ClearFailReads() = failReadsFrom <- Set.empty
    member _.SetFailWrite(addr: uint64) = failWritesTo <- failWritesTo.Add addr
    member _.ClearFailWrites() = failWritesTo <- Set.empty

    member _.Find(addr: uint64, len: int) =
        let mutable res = None
        let mutable i = 0
        while res.IsNone && i < regions.Count do
            let (b, buf) = regions.[i]
            if len >= 0 && addr >= b && (addr - b) <= uint64 buf.Length && uint64 len <= uint64 buf.Length - (addr - b) then
                res <- Some (buf, int (addr - b))
            i <- i + 1
        res

    member this.WriteBytes(addr: uint64, src: byte[]) =
        match this.Find(addr, src.Length) with
        | Some (buf, off) -> Buffer.BlockCopy(src, 0, buf, off, src.Length)
        | None -> failwithf "TestHost.WriteBytes unmapped 0x%x len=%d" addr src.Length

    member this.ReadBytes(addr: uint64, len: int) : byte[] =
        match this.Find(addr, len) with
        | Some (buf, off) ->
            let dst = Array.zeroCreate<byte> len
            Buffer.BlockCopy(buf, off, dst, 0, len)
            dst
        | None -> failwithf "TestHost.ReadBytes unmapped 0x%x len=%d" addr len

    interface IAhciHost with
        member this.DmaRead(addr, dst, off, len) =
            if failReadsFrom.Contains addr then false
            else
                match this.Find(addr, len) with
                | Some (buf, bOff) when off >= 0 && off + len <= dst.Length ->
                    Buffer.BlockCopy(buf, bOff, dst, off, len)
                    true
                | _ -> false

        member this.DmaWrite(addr, src, off, len) =
            if failWritesTo.Contains addr then false
            else
                match this.Find(addr, len) with
                | Some (buf, bOff) when off >= 0 && off + len <= src.Length ->
                    Buffer.BlockCopy(src, off, buf, bOff, len)
                    true
                | _ -> false

        member _.IrqSetLevel(asserted) =
            irqEvents.Add asserted

        member _.ClockNowNs() =
            clockNs <- clockNs + 100L
            clockNs

        member _.Log(_) = ()

let private portOff (port: int) (reg: int) = uint64 (PortRegsBase + port * PortRegsStride + reg)

let private setupPort (ctrl: AhciController) (port: int) (clb: uint64) (fb: uint64) =
    ctrl.Write32(portOff port PxClb, uint32 clb)
    ctrl.Write32(portOff port PxClbu, uint32 (clb >>> 32))
    ctrl.Write32(portOff port PxFb, uint32 fb)
    ctrl.Write32(portOff port PxFbu, uint32 (fb >>> 32))
    ctrl.Write32(portOff port PxSerr, 0xFFFFFFFFu)
    ctrl.Write32(portOff port PxIs, 0xFFFFFFFFu)
    ctrl.Write32(portOff port PxCmd, PxCmdFre ||| PxCmdSud ||| PxCmdPod ||| PxCmdSt)

let private writeCmd (host: TestHost) (clb: uint64) (slot: int) (ctba: uint64) (isWrite: bool) (cmd: byte) (lba: uint64) (count: uint16) (prds: (uint64 * int * bool) list) =
    let hdr = Array.zeroCreate<byte> CmdHeaderSize
    let dw0 = 5u ||| (if isWrite then CmdHdrWrite else 0u) ||| CmdHdrClearBusy ||| (uint32 prds.Length <<< 16)
    writeU32 hdr 0 dw0
    writeU32 hdr 4 0u
    writeU64 hdr 8 ctba
    host.WriteBytes(clb + uint64 (slot * CmdHeaderSize), hdr)

    let ct = Array.zeroCreate<byte> (PrdtOffsetInCmdTable + max 1 prds.Length * PrdtEntrySize)
    ct.[0] <- FisTypeH2d
    ct.[1] <- 0x80uy
    ct.[2] <- cmd
    ct.[4] <- byte (lba &&& 0xFFUL)
    ct.[5] <- byte ((lba >>> 8) &&& 0xFFUL)
    ct.[6] <- byte ((lba >>> 16) &&& 0xFFUL)
    ct.[7] <- 0x40uy
    ct.[8] <- byte ((lba >>> 24) &&& 0xFFUL)
    ct.[9] <- byte ((lba >>> 32) &&& 0xFFUL)
    ct.[10] <- byte ((lba >>> 40) &&& 0xFFUL)
    ct.[12] <- byte (count &&& 0xFFus)
    ct.[13] <- byte (count >>> 8)
    prds |> List.iteri (fun i (dba, len, irq) ->
        let off = PrdtOffsetInCmdTable + i * PrdtEntrySize
        writeU64 ct off dba
        let dbc = uint32 (len - 1) ||| (if irq then PrdInterrupt else 0u)
        writeU32 ct (off + 12) dbc)
    host.WriteBytes(ctba, ct)

let private makePattern (seed: byte) (len: int) =
    Array.init len (fun i -> byte ((int seed + i * 37) &&& 0xFF))

let private decodeAtaString (buf: byte[]) (off: int) (len: int) =
    let chars = Array.init len (fun i -> char buf.[off + (i ^^^ 1)])
    String(chars).TrimEnd(' ')

let private testHbaRegistersAndHandoff () =
    let host = TestHost()
    let cfg = { AhciConfig.Default with PortCount = 3; DefaultDiskSectors = 1024UL }
    let ctrl = AhciController(host, cfg)

    checkEq "HBA VS is AHCI 1.3.1" (ctrl.Read32(uint64 HbaVs)) 0x00010301u
    checkEq "HBA PI for 3 ports" (ctrl.Read32(uint64 HbaPi)) 0x7u
    let cap = ctrl.Read32(uint64 HbaCap)
    checkEq "CAP.NP = 2 (3 ports)" (cap &&& 0x1Fu) 2u
    checkEq "CAP.NCS = 31 (32 slots)" ((cap >>> 8) &&& 0x1Fu) 31u
    check "CAP.S64A set" ((cap &&& CapS64a) <> 0u)
    check "CAP2.BOH set" ((ctrl.Read32(uint64 HbaCap2) &&& Cap2Boh) <> 0u)
    check "GHC.AE set" ((ctrl.Read32(uint64 HbaGhc) &&& GhcAe) <> 0u)

    // BIOS/OS handoff
    checkEq "BOHC starts BOS=1" (ctrl.Read32(uint64 HbaBohc) &&& BohcBos) BohcBos
    ctrl.Write32(uint64 HbaBohc, BohcOos)
    checkEq "BOHC handoff clears BOS" (ctrl.Read32(uint64 HbaBohc) &&& BohcBos) 0u
    checkEq "BOHC handoff sets OOS" (ctrl.Read32(uint64 HbaBohc) &&& BohcOos) BohcOos

    // GHC.AE remains 1 when CAP.SAM=1; GHC.IE toggles
    ctrl.Write32(uint64 HbaGhc, GhcIe)
    checkEq "GHC keeps AE and sets IE" (ctrl.Read32(uint64 HbaGhc)) (GhcAe ||| GhcIe)

    // Port defaults
    checkEq "Port 0 PxSIG SATA" (ctrl.Read32(portOff 0 PxSig)) SigSata
    checkEq "Port 0 PxSSTS active" (ctrl.Read32(portOff 0 PxSsts)) SstsActiveGen3
    checkEq "Port 0 PxTFD ready" (ctrl.Read32(portOff 0 PxTfd)) (uint32 AtaStReady)
    checkEq "Port 2 PxSIG SATA" (ctrl.Read32(portOff 2 PxSig)) SigSata

    // Alignment masks on PxCLB and PxFB
    ctrl.Write32(portOff 0 PxClb, 0x001003FFu)
    checkEq "PxCLB masks lower 10 bits" (ctrl.Read32(portOff 0 PxClb)) 0x00100000u
    ctrl.Write32(portOff 0 PxFb, 0x002000FFu)
    checkEq "PxFB masks lower 8 bits" (ctrl.Read32(portOff 0 PxFb)) 0x00200000u

    // Byte-granular MMIO access (16-bit read/write of PxIS / GHC)
    let buf = Array.zeroCreate<byte> 4
    ctrl.MmioRead(uint64 HbaVs, buf)
    checkEq "MmioRead VS matches" (readU32 buf 0) 0x00010301u

let private testIdentifyAndFisDelivery () =
    let host = TestHost()
    let cfg = { AhciConfig.Default with PortCount = 1; DefaultDiskSectors = 2048UL; DefaultSerialPrefix = "SNTEST" }
    let ctrl = AhciController(host, cfg)
    let clb = 0x10000UL
    let fb = 0x11000UL
    let ctba = 0x12000UL
    let idBuf = 0x13000UL
    host.AddRegion(0x10000UL, 0x10000) |> ignore

    setupPort ctrl 0 clb fb
    check "PxCMD.FR reflects FRE" ((ctrl.Read32(portOff 0 PxCmd) &&& PxCmdFr) <> 0u)
    check "PxCMD.CR reflects ST" ((ctrl.Read32(portOff 0 PxCmd) &&& PxCmdCr) <> 0u)

    writeCmd host clb 0 ctba false AtaCmdIdentifyDevice 0UL 0us [ (idBuf, SectorSize, true) ]
    ctrl.Write32(portOff 0 PxCi, 1u)

    checkEq "IDENTIFY clears PxCI" (ctrl.Read32(portOff 0 PxCi)) 0u
    checkEq "IDENTIFY PRDBC = 512" (readU32 (host.ReadBytes(clb + 4UL, 4)) 0) 512u
    check "IDENTIFY sets PxIS.PSS" ((ctrl.Read32(portOff 0 PxIs) &&& PxIsPss) <> 0u)
    check "IDENTIFY sets PxIS.DHRS" ((ctrl.Read32(portOff 0 PxIs) &&& PxIsDhrs) <> 0u)
    check "IDENTIFY sets PxIS.DPS" ((ctrl.Read32(portOff 0 PxIs) &&& PxIsDps) <> 0u)

    // Verify PIO Setup FIS at PxFB+0x20 and D2H Register FIS at PxFB+0x40
    let pioFis = host.ReadBytes(fb + uint64 FisOffPioSetup, 20)
    checkEq "PIO Setup FIS type 0x5F" pioFis.[0] FisTypePioSetup
    checkEq "PIO Setup FIS status 0x58" pioFis.[2] AtaStPioIn
    checkEq "PIO Setup FIS e_status 0x50" pioFis.[15] AtaStReady
    checkEq "PIO Setup FIS xfer len 512" (readU16 pioFis 16) 512us

    let d2hFis = host.ReadBytes(fb + uint64 FisOffD2hReg, 20)
    checkEq "D2H FIS type 0x34" d2hFis.[0] FisTypeD2h
    checkEq "D2H FIS status 0x50" d2hFis.[2] AtaStReady
    checkEq "D2H FIS error 0" d2hFis.[3] 0uy

    // Verify IDENTIFY data contents & checksum
    let id = host.ReadBytes(idBuf, SectorSize)
    checkEq "IDENTIFY serial" (decodeAtaString id 20 20) "SNTEST0000"
    checkEq "IDENTIFY model" (decodeAtaString id 54 40) cfg.DefaultModel
    check "IDENTIFY LBA48 supported (word 83 bit 10)" ((readU16 id 166 &&& (1us <<< 10)) <> 0us)
    checkEq "IDENTIFY LBA48 sectors" (readU64 id 200) 2048UL
    checkEq "IDENTIFY word 106 = 0x4000" (readU16 id 212) 0x4000us
    checkEq "IDENTIFY checksum signature" id.[510] 0xA5uy
    let sum = id |> Array.sumBy int
    checkEq "IDENTIFY byte sum % 256 == 0" (sum &&& 0xFF) 0

let private testMultiPrdtScatterGatherAndHigh64 () =
    let host = TestHost()
    let ctrl = AhciController(host, { AhciConfig.Default with PortCount = 1; DefaultDiskSectors = 4096UL })
    let clb = 0x00000002_00000000UL
    let fb  = 0x00000002_00001000UL
    let ctba = 0x00000002_00002000UL
    let wSeg0 = 0x00000002_00010000UL
    let wSeg1 = 0x00000003_00020000UL
    let wSeg2 = 0x00000003_00030000UL
    let rSeg0 = 0x00000004_00010000UL
    let rSeg1 = 0x00000004_00020000UL
    let rSeg2 = 0x00000004_00030000UL

    host.AddRegion(clb, 0x4000) |> ignore
    host.AddRegion(wSeg0, 1024) |> ignore
    host.AddRegion(wSeg1, 512) |> ignore
    host.AddRegion(wSeg2, 1536) |> ignore
    host.AddRegion(rSeg0, 512) |> ignore
    host.AddRegion(rSeg1, 1536) |> ignore
    host.AddRegion(rSeg2, 1024) |> ignore

    setupPort ctrl 0 clb fb

    // Write 6 sectors (3072B) across 3 asymmetric PRDT entries above 4 GiB.
    let full = makePattern 0x3Cuy 3072
    host.WriteBytes(wSeg0, full.[0 .. 1023])
    host.WriteBytes(wSeg1, full.[1024 .. 1535])
    host.WriteBytes(wSeg2, full.[1536 .. 3071])

    writeCmd host clb 0 ctba true AtaCmdWriteDmaExt 100UL 6us
        [ (wSeg0, 1024, false); (wSeg1, 512, false); (wSeg2, 1536, true) ]
    ctrl.Write32(portOff 0 PxCi, 1u)
    checkEq "Multi-PRDT write clears PxCI" (ctrl.Read32(portOff 0 PxCi)) 0u
    checkEq "Multi-PRDT write PRDBC" (readU32 (host.ReadBytes(clb + 4UL, 4)) 0) 3072u
    checkEq "Multi-PRDT write TFD ready" (ctrl.Read32(portOff 0 PxTfd)) (uint32 AtaStReady)
    ctrl.Write32(portOff 0 PxIs, 0xFFFFFFFFu)

    // Read 6 sectors back using a DIFFERENT 3-PRDT split above 4 GiB.
    writeCmd host clb 2 ctba false AtaCmdReadDmaExt 100UL 6us
        [ (rSeg0, 512, false); (rSeg1, 1536, false); (rSeg2, 1024, true) ]
    ctrl.Write32(portOff 0 PxCi, 1u <<< 2)
    checkEq "Multi-PRDT read clears PxCI slot 2" (ctrl.Read32(portOff 0 PxCi)) 0u
    checkEq "Multi-PRDT read PRDBC slot 2" (readU32 (host.ReadBytes(clb + uint64 (2 * CmdHeaderSize) + 4UL, 4)) 0) 3072u

    let got = Array.concat [ host.ReadBytes(rSeg0, 512); host.ReadBytes(rSeg1, 1536); host.ReadBytes(rSeg2, 1024) ]
    checkEq "Multi-PRDT >4 GiB round-trip matches byte-for-byte" got full

    // FLUSH CACHE EXT
    ctrl.Write32(portOff 0 PxIs, 0xFFFFFFFFu)
    writeCmd host clb 0 ctba false AtaCmdFlushCacheExt 0UL 0us []
    ctrl.Write32(portOff 0 PxCi, 1u)
    checkEq "FLUSH clears PxCI" (ctrl.Read32(portOff 0 PxCi)) 0u
    checkEq "FLUSH TFD ready" (ctrl.Read32(portOff 0 PxTfd)) (uint32 AtaStReady)
    checkEq "FLUSH counter incremented" ctrl.Stats.Flushes 1UL
    checkEq "Stats bytes written" ctrl.Stats.BytesWritten 3072UL
    checkEq "Stats bytes read" ctrl.Stats.BytesRead 3072UL

let private testErrorsAndTfdStatus () =
    let host = TestHost()
    let ctrl = AhciController(host, { AhciConfig.Default with PortCount = 1; DefaultDiskSectors = 64UL })
    let clb = 0x20000UL
    let fb = 0x21000UL
    let ctba = 0x22000UL
    let data = 0x23000UL
    host.AddRegion(0x20000UL, 0x10000) |> ignore
    setupPort ctrl 0 clb fb

    // Out-of-range READ DMA EXT
    writeCmd host clb 0 ctba false AtaCmdReadDmaExt 63UL 2us [ (data, 1024, true) ]
    ctrl.Write32(portOff 0 PxCi, 1u)
    checkEq "OOB READ clears PxCI" (ctrl.Read32(portOff 0 PxCi)) 0u
    let tfdRead = ctrl.Read32(portOff 0 PxTfd)
    check "OOB READ sets TFD.ERR" ((tfdRead &&& uint32 AtaStErr) <> 0u)
    checkEq "OOB READ sets TFD error IDNF" (byte (tfdRead >>> 8)) AtaErrIdnf
    check "OOB READ sets PxIS.TFES" ((ctrl.Read32(portOff 0 PxIs) &&& PxIsTfes) <> 0u)
    let errFis = host.ReadBytes(fb + uint64 FisOffD2hReg, 20)
    checkEq "OOB READ error D2H FIS status" errFis.[2] AtaStError
    checkEq "OOB READ error D2H FIS error" errFis.[3] AtaErrIdnf
    ctrl.Write32(portOff 0 PxIs, 0xFFFFFFFFu)

    // Out-of-range WRITE DMA EXT
    writeCmd host clb 0 ctba true AtaCmdWriteDmaExt 64UL 1us [ (data, 512, true) ]
    ctrl.Write32(portOff 0 PxCi, 1u)
    checkEq "OOB WRITE sets TFD error IDNF" (byte (ctrl.Read32(portOff 0 PxTfd) >>> 8)) AtaErrIdnf
    ctrl.Write32(portOff 0 PxIs, 0xFFFFFFFFu)

    // Invalid ATA command (0xFF)
    writeCmd host clb 0 ctba false 0xFFuy 0UL 1us [ (data, 512, true) ]
    ctrl.Write32(portOff 0 PxCi, 1u)
    check "Invalid cmd sets TFD.ERR" ((ctrl.Read32(portOff 0 PxTfd) &&& uint32 AtaStErr) <> 0u)
    checkEq "Invalid cmd sets TFD error ABRT" (byte (ctrl.Read32(portOff 0 PxTfd) >>> 8)) AtaErrAbrt
    check "Invalid cmd sets PxIS.TFES" ((ctrl.Read32(portOff 0 PxIs) &&& PxIsTfes) <> 0u)
    ctrl.Write32(portOff 0 PxIs, 0xFFFFFFFFu)

    // Short PRDT (overflow)
    writeCmd host clb 0 ctba false AtaCmdReadDmaExt 0UL 2us [ (data, 512, true) ]
    ctrl.Write32(portOff 0 PxCi, 1u)
    check "Short PRDT sets PxIS.OFS" ((ctrl.Read32(portOff 0 PxIs) &&& PxIsOfs) <> 0u)
    check "Short PRDT sets PxIS.TFES" ((ctrl.Read32(portOff 0 PxIs) &&& PxIsTfes) <> 0u)
    ctrl.Write32(portOff 0 PxIs, 0xFFFFFFFFu)

    // DMA fault reading command table
    host.SetFailRead ctba
    writeCmd host clb 0 ctba false AtaCmdIdentifyDevice 0UL 0us [ (data, 512, true) ]
    ctrl.Write32(portOff 0 PxCi, 1u)
    host.ClearFailReads()
    check "CTBA DMA fault sets PxIS.HBFS" ((ctrl.Read32(portOff 0 PxIs) &&& PxIsHbfs) <> 0u)
    checkEq "Errored command count = 5" ctrl.Stats.CommandsErrored 5UL

    // Write direction mismatch (W=0 on WRITE DMA EXT)
    ctrl.Write32(portOff 0 PxIs, 0xFFFFFFFFu)
    writeCmd host clb 0 ctba false AtaCmdWriteDmaExt 0UL 1us [ (data, 512, true) ]
    ctrl.Write32(portOff 0 PxCi, 1u)
    check "Write dir mismatch sets HBDS" ((ctrl.Read32(portOff 0 PxIs) &&& PxIsHbds) <> 0u)

let private testIrqGatingAndW1cClear () =
    let host = TestHost()
    let ctrl = AhciController(host, { AhciConfig.Default with PortCount = 2; DefaultDiskSectors = 128UL })
    let mem = 0x30000UL
    host.AddRegion(mem, 0x10000) |> ignore

    setupPort ctrl 0 mem (mem + 0x1000UL)
    setupPort ctrl 1 (mem + 0x4000UL) (mem + 0x5000UL)

    // PxIE=0, GHC.IE=0: command sets PxIS but NOT HBA.IS and NOT IRQ.
    writeCmd host mem 0 (mem + 0x2000UL) false AtaCmdFlushCacheExt 0UL 0us []
    ctrl.Write32(portOff 0 PxCi, 1u)
    check "PxIS.DHRS set even when masked" ((ctrl.Read32(portOff 0 PxIs) &&& PxIsDhrs) <> 0u)
    checkEq "HBA.IS stays 0 when PxIE=0" (ctrl.Read32(uint64 HbaIs)) 0u
    check "IRQ not asserted when masked" (not ctrl.IrqAsserted)

    // Enable PxIE on port 0, keep GHC.IE=0 -> HBA.IS bit 0 sets, IRQ still deasserted.
    ctrl.Write32(portOff 0 PxIe, PxIsDhrs)
    checkEq "HBA.IS bit 0 set when PxIE enabled" (ctrl.Read32(uint64 HbaIs)) 1u
    check "IRQ still deasserted when GHC.IE=0" (not ctrl.IrqAsserted)

    // Enable GHC.IE -> IRQ asserts immediately.
    ctrl.Write32(uint64 HbaGhc, GhcAe ||| GhcIe)
    check "IRQ asserts when GHC.IE=1 and HBA.IS!=0" ctrl.IrqAsserted

    // W1C on HBA.IS while PxIS is still set keeps HBA.IS bit 0 asserted (level-triggered).
    ctrl.Write32(uint64 HbaIs, 1u)
    checkEq "HBA.IS remains 1 while PxIS&PxIE!=0" (ctrl.Read32(uint64 HbaIs)) 1u
    check "IRQ remains asserted" ctrl.IrqAsserted

    // Multi-port: issue on port 1 as well, check clearing port 0 leaves port 1 asserted.
    ctrl.Write32(portOff 1 PxIe, PxIsDhrs)
    writeCmd host (mem + 0x4000UL) 0 (mem + 0x6000UL) false AtaCmdFlushCacheExt 0UL 0us []
    ctrl.Write32(portOff 1 PxCi, 1u)
    checkEq "HBA.IS has both ports 0 and 1" (ctrl.Read32(uint64 HbaIs)) 3u

    // Clear port 0 PxIS then HBA.IS bit 0 -> bit 1 remains set and IRQ stays asserted.
    ctrl.Write32(portOff 0 PxIs, PxIsDhrs)
    ctrl.Write32(uint64 HbaIs, 1u)
    checkEq "HBA.IS bit 1 still set" (ctrl.Read32(uint64 HbaIs)) 2u
    check "IRQ stays asserted for port 1" ctrl.IrqAsserted

    // Updating port 0 PxIE while port 1 has PxIS cleared but HBA.IS bit 1 still latched must NOT drop bit 1.
    ctrl.Write32(portOff 1 PxIs, PxIsDhrs)
    ctrl.Write32(portOff 0 PxIe, PxIsDhrs ||| PxIsPss)
    checkEq "Unrelated PxIE write preserves latched HBA.IS bit 1" (ctrl.Read32(uint64 HbaIs)) 2u

    // Clear HBA.IS bit 1 -> IRQ deasserts.
    ctrl.Write32(uint64 HbaIs, 2u)
    checkEq "HBA.IS cleared to 0" (ctrl.Read32(uint64 HbaIs)) 0u
    check "IRQ deasserted after W1C ack" (not ctrl.IrqAsserted)

let private testComResetAndHbaResetAndPxSact () =
    let host = TestHost()
    let ctrl = AhciController(host, { AhciConfig.Default with PortCount = 2; DefaultDiskSectors = 256UL })
    let mem = 0x40000UL
    host.AddRegion(mem, 0x10000) |> ignore

    setupPort ctrl 0 mem (mem + 0x1000UL)
    ctrl.Write32(portOff 0 PxSact, 0x55u)
    checkEq "PxSACT RW1S" (ctrl.Read32(portOff 0 PxSact)) 0x55u

    // Trigger COMRESET (DET=1)
    ctrl.Write32(portOff 0 PxSctl, SctlDetReset)
    checkEq "During COMRESET PxSSTS.DET=0" (ctrl.Read32(portOff 0 PxSsts) &&& SstsDetMask) 0u
    checkEq "During COMRESET PxSACT cleared" (ctrl.Read32(portOff 0 PxSact)) 0u
    check "During COMRESET PxTFD.BSY set" ((ctrl.Read32(portOff 0 PxTfd) &&& uint32 AtaStBsy) <> 0u)

    // Release COMRESET (DET=0)
    ctrl.Write32(portOff 0 PxSctl, 0u)
    checkEq "After COMRESET PxSSTS active" (ctrl.Read32(portOff 0 PxSsts)) SstsActiveGen3
    checkEq "After COMRESET PxSIG SATA" (ctrl.Read32(portOff 0 PxSig)) SigSata
    checkEq "After COMRESET PxTFD ready" (ctrl.Read32(portOff 0 PxTfd)) (uint32 AtaStReady)
    check "After COMRESET PxSERR.DIAG.X set" ((ctrl.Read32(portOff 0 PxSerr) &&& SerrDiagX) <> 0u)
    let initFis = host.ReadBytes(mem + 0x1000UL + uint64 FisOffD2hReg, 20)
    checkEq "After COMRESET D2H FIS delivered" initFis.[0] FisTypeD2h
    checkEq "COMRESET counter = 1" ctrl.Stats.ComResets 1UL

    // Detach port 1 (empty port) and check registers
    check "DetachDisk port 1" (ctrl.DetachDisk 1)
    checkEq "Detached port PxSSTS=0" (ctrl.Read32(portOff 1 PxSsts)) 0u
    checkEq "Detached port PxSIG=0xFFFFFFFF" (ctrl.Read32(portOff 1 PxSig)) SigNone

    // HBA Reset via GHC.HR
    ctrl.Write32(uint64 HbaBohc, BohcOos)
    ctrl.Write32(uint64 HbaGhc, GhcAe ||| GhcIe)
    ctrl.Write32(uint64 HbaGhc, GhcAe ||| GhcHr)
    checkEq "GHC.HR self-clears" (ctrl.Read32(uint64 HbaGhc) &&& GhcHr) 0u
    checkEq "GHC.IE cleared by reset" (ctrl.Read32(uint64 HbaGhc) &&& GhcIe) 0u
    checkEq "GHC.AE remains 1 after reset" (ctrl.Read32(uint64 HbaGhc) &&& GhcAe) GhcAe
    checkEq "BOHC.OOS preserved across reset" (ctrl.Read32(uint64 HbaBohc) &&& BohcOos) BohcOos
    checkEq "Port 0 PxCLB cleared by reset" (ctrl.Read32(portOff 0 PxClb)) 0u
    checkEq "Port 0 PxCMD cleared by reset" (ctrl.Read32(portOff 0 PxCmd)) 0u
    checkEq "Port 0 PxSIG still SATA" (ctrl.Read32(portOff 0 PxSig)) SigSata
    checkEq "Port 1 still detached after reset" (ctrl.Read32(portOff 1 PxSig)) SigNone
    checkEq "HBA reset counter = 1" ctrl.Stats.HbaResets 1UL

[<EntryPoint>]
let main _ =
    testHbaRegistersAndHandoff ()
    testIdentifyAndFisDelivery ()
    testMultiPrdtScatterGatherAndHigh64 ()
    testErrorsAndTfdStatus ()
    testIrqGatingAndW1cClear ()
    testComResetAndHbaResetAndPxSact ()
    printfn "FakeAhci.Tests: %d passed, %d failed (total %d)" passed failed (passed + failed)
    if failed = 0 then 0 else 1
