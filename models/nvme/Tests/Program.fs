module FakeNvme.Tests.Program

open System
open System.Collections.Generic
open System.Text
open FakeNvme
open FakeNvme.NvmeRegs

/// Minimal guest-RAM + interrupt + clock harness acting as the PCIe root complex.
type SimHost(ramBytes: int) =
    let ram = Array.zeroCreate<byte> ramBytes
    let mutable nowNs = 1_000_000_000L
    let mutable irqMode = IrqModeIntx
    let mutable intxLevel = false
    let raisedIrqs = ResizeArray<int>()
    let logs = ResizeArray<string>()

    member _.Ram = ram
    member _.RaisedIrqs = raisedIrqs
    member _.IntxLevel = intxLevel
    member _.Logs = logs
    member _.SetIrqMode(m: int) = irqMode <- m
    member _.AdvanceNs(delta: int64) = nowNs <- nowNs + delta
    member _.ClearIrqs() = raisedIrqs.Clear()

    member _.WriteBytes(gpa: uint64, src: byte[]) =
        Buffer.BlockCopy(src, 0, ram, int gpa, src.Length)

    member _.ReadBytes(gpa: uint64, len: int) =
        let dst = Array.zeroCreate<byte> len
        Buffer.BlockCopy(ram, int gpa, dst, 0, len)
        dst

    member _.ReadU32(gpa: uint64) = readU32 ram (int gpa)
    member _.ReadU64(gpa: uint64) = readU64 ram (int gpa)
    member _.WriteU64(gpa: uint64, v: uint64) = writeU64 ram (int gpa) v
    member _.ZeroRange(gpa: uint64, len: int) = Array.Clear(ram, int gpa, len)

    interface INvmeHost with
        member _.DmaRead(addr, dst, off, len) =
            if addr + uint64 len > uint64 ram.Length then -1
            else
                Buffer.BlockCopy(ram, int addr, dst, off, len)
                0

        member _.DmaWrite(addr, src, off, len) =
            if addr + uint64 len > uint64 ram.Length then -1
            else
                Buffer.BlockCopy(src, off, ram, int addr, len)
                0

        member _.IrqRaise(vector) = raisedIrqs.Add(vector)
        member _.IrqSetLevel(asserted) = intxLevel <- asserted
        member _.IrqMode() = irqMode
        member _.MsixVectorMasked(_) = false
        member _.ClockNowNs() = nowNs
        member _.Log(msg) = logs.Add(msg)

/// Helper wrapping BAR0 register reads/writes and SQ/CQ ring state like an OS driver.
type DriverQueue(qid: int, sqAddr: uint64, cqAddr: uint64, depth: int) =
    member _.Qid = qid
    member _.SqAddr = sqAddr
    member _.CqAddr = cqAddr
    member _.Depth = depth
    member val SqTail = 0 with get, set
    member val CqHead = 0 with get, set
    member val CqPhase = 1 with get, set
    member val NextCid = 1us with get, set

    member this.AllocCid() =
        let c = this.NextCid
        this.NextCid <- if c = 0xFFFEus then 1us else c + 1us
        c

type CqeResult =
    { Dw0: uint32
      SqHead: uint16
      SqId: uint16
      Cid: uint16
      Phase: int
      Status: int }

type NvmeDriver(host: SimHost, ctrl: NvmeController) =
    let r32 (off: int) =
        let b = Array.zeroCreate<byte> 4
        ctrl.BarRead(uint64 off, b)
        readU32 b 0

    let r64 (off: int) =
        let b = Array.zeroCreate<byte> 8
        ctrl.BarRead(uint64 off, b)
        readU64 b 0

    let w32 (off: int) (v: uint32) =
        let b = Array.zeroCreate<byte> 4
        writeU32 b 0 v
        ctrl.BarWrite(uint64 off, b)

    let w64 (off: int) (v: uint64) =
        let b = Array.zeroCreate<byte> 8
        writeU64 b 0 v
        ctrl.BarWrite(uint64 off, b)

    let cfgR (off: int) (len: int) =
        match ctrl.ConfigRead(off, len) with
        | ValueSome v -> v
        | ValueNone -> failwith ("ConfigRead returned None at 0x" + off.ToString("x"))

    member _.R32 = r32
    member _.R64 = r64
    member _.W32 = w32
    member _.W64 = w64
    member _.CfgR = cfgR
    member _.CfgW(off: int, len: int, v: uint32) = ctrl.ConfigWrite(off, len, v)

    member _.Submit(q: DriverQueue, opc: byte, nsid: uint32, prp1: uint64, prp2: uint64, cdw10: uint32, cdw11: uint32, cdw12: uint32) =
        let cid = q.AllocCid()
        let sqe = Array.zeroCreate<byte> SqeSize
        sqe.[0] <- opc
        writeU16 sqe 2 cid
        writeU32 sqe 4 nsid
        writeU64 sqe 24 prp1
        writeU64 sqe 32 prp2
        writeU32 sqe 40 cdw10
        writeU32 sqe 44 cdw11
        writeU32 sqe 48 cdw12
        let slot = q.SqAddr + uint64 (q.SqTail * SqeSize)
        host.WriteBytes(slot, sqe)
        q.SqTail <- (q.SqTail + 1) % q.Depth
        w32 (sqDoorbellOff q.Qid 0) (uint32 q.SqTail)
        cid

    member _.TryReap(q: DriverQueue) : CqeResult option =
        let addr = q.CqAddr + uint64 (q.CqHead * CqeSize)
        let cqe = host.ReadBytes(addr, CqeSize)
        let dw3 = readU32 cqe 12
        let phase = int ((dw3 >>> 16) &&& 1u)
        if phase <> q.CqPhase then None
        else
            let res =
                { Dw0 = readU32 cqe 0
                  SqHead = readU16 cqe 8
                  SqId = readU16 cqe 10
                  Cid = uint16 (dw3 &&& 0xFFFFu)
                  Phase = phase
                  Status = int ((dw3 >>> 17) &&& 0x7FFFu) }
            if q.CqHead + 1 >= q.Depth then
                q.CqHead <- 0
                q.CqPhase <- q.CqPhase ^^^ 1
            else
                q.CqHead <- q.CqHead + 1
            w32 (cqDoorbellOff q.Qid 0) (uint32 q.CqHead)
            Some res

    member this.Reap(q: DriverQueue) : CqeResult =
        match this.TryReap(q) with
        | Some c -> c
        | None -> failwith ("Expected CQE on queue " + string q.Qid + " but phase bit did not match")

    member this.Exec(q: DriverQueue, opc: byte, nsid: uint32, prp1: uint64, prp2: uint64, cdw10: uint32, cdw11: uint32, cdw12: uint32) =
        let cid = this.Submit(q, opc, nsid, prp1, prp2, cdw10, cdw11, cdw12)
        let cqe = this.Reap(q)
        if cqe.Cid <> cid then failwith ("CID mismatch: expected " + string cid + " got " + string cqe.Cid)
        if int cqe.SqId <> q.Qid then failwith ("SQID mismatch: expected " + string q.Qid + " got " + string cqe.SqId)
        cqe

let assertEq label expected actual =
    if expected <> actual then
        failwith (label + ": expected " + string expected + " but got " + string actual)

let assertTrue label cond =
    if not cond then
        failwith ("Assertion failed: " + label)

let readAscii (b: byte[]) (off: int) (len: int) =
    Encoding.ASCII.GetString(b, off, len).TrimEnd(' ')

let makePattern (seed: int) (len: int) =
    let b = Array.zeroCreate<byte> len
    for i in 0 .. len - 1 do
        b.[i] <- byte (((i * 37) + seed * 13 + (i >>> 8) * 7) &&& 0xFF)
    b

let createFresh () =
    let host = SimHost(4 * 1024 * 1024) // 4 MiB guest RAM
    let opts =
        { NvmeOptions.Default with
            NamespaceCount = 2
            NamespaceSizeBytes = 4UL * 1024UL * 1024UL // 4 MiB per NS (8192 x 512 B blocks)
            BlockSize = 512
            QueueDepth = 16
            MaxIoQueues = 8 }
    let ctrl = NvmeController(host, opts)
    let drv = NvmeDriver(host, ctrl)
    host, ctrl, drv

let enablePciAndCtrl (host: SimHost) (drv: NvmeDriver) (asqAddr: uint64) (acqAddr: uint64) (depth: int) =
    drv.CfgW(0x10, 4, 0xFE000000u)
    drv.CfgW(0x14, 4, 0x00000000u)
    drv.CfgW(0x04, 2, uint32 (PciCommandMem ||| PciCommandBusMaster))
    host.ZeroRange(asqAddr, depth * SqeSize)
    host.ZeroRange(acqAddr, depth * CqeSize)
    drv.W32 RegAqa (uint32 ((depth - 1) ||| ((depth - 1) <<< 16)))
    drv.W64 RegAsq asqAddr
    drv.W64 RegAcq acqAddr
    drv.W32 RegCc ((4u <<< 20) ||| (6u <<< 16) ||| CcEn)
    assertEq "CSTS.RDY after enable" CstsRdy (drv.R32 RegCsts &&& CstsRdy)
    DriverQueue(0, asqAddr, acqAddr, depth)

// Fixed non-overlapping guest RAM addresses
let [<Literal>] AsqAddr = 0x010000UL
let [<Literal>] AcqAddr = 0x011000UL
let [<Literal>] IdBufAddr = 0x012000UL
let [<Literal>] IoCq1Addr = 0x020000UL
let [<Literal>] IoSq1Addr = 0x021000UL
let [<Literal>] IoCq2Addr = 0x022000UL
let [<Literal>] IoSq2Addr = 0x023000UL
let [<Literal>] DataBaseAddr = 0x040000UL
let [<Literal>] PrpListAddr1 = 0x100000UL
let [<Literal>] PrpListAddr2 = 0x101000UL

let mutable passed = 0
let mutable failed = 0

let runTest (name: string) (fn: unit -> unit) =
    try
        fn ()
        passed <- passed + 1
        printfn "  [PASS] %s" name
    with ex ->
        failed <- failed + 1
        printfn "  [FAIL] %s: %s" name ex.Message

[<EntryPoint>]
let main _ =
    printfn "Running FakeNvme NVMe 1.4 behavioral tests..."

    runTest "PCIe config probe, BAR0 16 KiB sizing, capability chain & DSN" (fun () ->
        let _, ctrl, drv = createFresh ()
        assertEq "VID" DefaultVendorId (uint16 (drv.CfgR 0x00 2))
        assertEq "DID" DefaultDeviceId (uint16 (drv.CfgR 0x02 2))
        let classCode =
            (drv.CfgR 0x09 1) ||| ((drv.CfgR 0x0A 1) <<< 8) ||| ((drv.CfgR 0x0B 1) <<< 16)
        assertEq "ClassCode" ClassCodeNvme classCode
        assertEq "INTx pin" 1u (drv.CfgR 0x3D 1)

        // 64-bit BAR0 sizing probe
        drv.CfgW(0x10, 4, 0xFFFFFFFFu)
        assertEq "BAR0 size mask" 0xFFFFC004u (drv.CfgR 0x10 4)
        drv.CfgW(0x14, 4, 0xFFFFFFFFu)
        assertEq "BAR1 size mask" 0xFFFFFFFFu (drv.CfgR 0x14 4)
        drv.CfgW(0x10, 4, 0xFE100000u)
        drv.CfgW(0x14, 4, 0x00000004u)
        assertEq "BAR0 64-bit addr" 0x00000004FE100000UL ctrl.Bar0Address

        // Walk PCI capability chain: 0x34 -> MSI-X -> MSI -> PM -> PCIe -> 0
        let seen = ResizeArray<uint32>()
        let mutable ptr = int (drv.CfgR 0x34 1)
        let mutable guard = 0
        while ptr <> 0 && guard < 16 do
            guard <- guard + 1
            seen.Add(drv.CfgR ptr 1)
            ptr <- int (drv.CfgR (ptr + 1) 1)
        assertEq "Cap count" 4 seen.Count
        assertEq "Cap[0] MSI-X" 0x11u seen.[0]
        assertEq "Cap[1] MSI" 0x05u seen.[1]
        assertEq "Cap[2] PM" 0x01u seen.[2]
        assertEq "Cap[3] PCIe" 0x10u seen.[3]
        assertEq "ExtCap DSN ID" 0x0003u (drv.CfgR PcieExtCapDsnOff 4 &&& 0xFFFFu)

        // Bus Master toggle (including byte-wide write)
        assertTrue "BME off initially" (not ctrl.BusMasterEnabled)
        drv.CfgW(0x04, 1, uint32 (PciCommandMem ||| PciCommandBusMaster))
        assertTrue "BME on after byte write" ctrl.BusMasterEnabled)

    runTest "Controller registers CAP/VS and CC.EN handshake + invalid CC CFS" (fun () ->
        let host, ctrl, drv = createFresh ()
        let cap = drv.R64 RegCap
        assertEq "CAP.MQES" 15UL (cap &&& 0xFFFFUL)
        assertEq "CAP.CQR" 1UL ((cap >>> 16) &&& 1UL)
        assertEq "CAP.DSTRD" 0UL ((cap >>> 32) &&& 0xFUL)
        assertEq "CAP.CSS.NVM" 1UL ((cap >>> 37) &&& 1UL)
        assertEq "CAP.MPSMIN" 0UL ((cap >>> 48) &&& 0xFUL)
        assertEq "VS" Version14 (drv.R32 RegVs)
        assertEq "CSTS initial" 0u (drv.R32 RegCsts)

        // Invalid IOSQES triggers CFS
        drv.CfgW(0x04, 2, uint32 (PciCommandMem ||| PciCommandBusMaster))
        drv.W32 RegAqa 0x000F000Fu
        drv.W64 RegAsq AsqAddr
        drv.W64 RegAcq AcqAddr
        drv.W32 RegCc ((4u <<< 20) ||| (5u <<< 16) ||| CcEn)
        assertEq "CSTS.CFS on bad IOSQES" CstsCfs (drv.R32 RegCsts &&& CstsCfs)
        assertEq "CSTS.RDY remains 0" 0u (drv.R32 RegCsts &&& CstsRdy)

        // Disable clears CFS, then valid enable sets RDY=1
        drv.W32 RegCc 0u
        assertEq "CSTS cleared after CC.EN=0" 0u (drv.R32 RegCsts)
        let _ = enablePciAndCtrl host drv AsqAddr AcqAddr 16
        assertTrue "Controller enabled" ctrl.IsEnabled)

    runTest "Admin IDENTIFY (CNS=1, CNS=0, CNS=2, CNS=3) and Features" (fun () ->
        let host, _, drv = createFresh ()
        let aq = enablePciAndCtrl host drv AsqAddr AcqAddr 16

        // CNS=1 Controller
        let cqe1 = drv.Exec(aq, AdminIdentify, 0u, IdBufAddr, 0UL, uint32 CnsController, 0u, 0u)
        assertEq "Identify Ctrl status" StatusSuccess cqe1.Status
        let id = host.ReadBytes(IdBufAddr, PageSize)
        assertEq "ID.VID" DefaultVendorId (readU16 id 0)
        assertEq "ID.SN" "RBTNVME0000000001" (readAscii id 4 20)
        assertEq "ID.MN" "RBT-OS Virtual NVMe 1.4 SSD" (readAscii id 24 40)
        assertEq "ID.FR" "1.4.0RBT" (readAscii id 64 8)
        assertEq "ID.MDTS" 5uy id.[77]
        assertEq "ID.NN" 2u (readU32 id 516)
        assertEq "ID.VWC" 1uy id.[525]
        assertEq "ID.ONCS DSM|WZ" 0x000Cus (readU16 id 520)

        // CNS=2 Active Namespace List
        let cqe2 = drv.Exec(aq, AdminIdentify, 0u, IdBufAddr, 0UL, uint32 CnsActiveNsList, 0u, 0u)
        assertEq "Active NS list status" StatusSuccess cqe2.Status
        let nsl = host.ReadBytes(IdBufAddr, PageSize)
        assertEq "Active NS[0]" 1u (readU32 nsl 0)
        assertEq "Active NS[1]" 2u (readU32 nsl 4)
        assertEq "Active NS[2] terminator" 0u (readU32 nsl 8)

        // CNS=0 Namespace 1
        let cqe0 = drv.Exec(aq, AdminIdentify, 1u, IdBufAddr, 0UL, uint32 CnsNamespace, 0u, 0u)
        assertEq "Identify NS1 status" StatusSuccess cqe0.Status
        let ns1 = host.ReadBytes(IdBufAddr, PageSize)
        assertEq "NS1.NSZE" 8192UL (readU64 ns1 0)
        assertEq "NS1.NCAP" 8192UL (readU64 ns1 8)
        assertEq "NS1.LBADS" 9u ((readU32 ns1 128 >>> 16) &&& 0xFFu)

        // Invalid Namespace
        let cqeBad = drv.Exec(aq, AdminIdentify, 99u, IdBufAddr, 0UL, uint32 CnsNamespace, 0u, 0u)
        assertEq "Invalid NS status" StatusInvalidNamespace cqeBad.Status

        // CNS=3 Descriptor List
        let cqe3 = drv.Exec(aq, AdminIdentify, 1u, IdBufAddr, 0UL, uint32 CnsNsDescList, 0u, 0u)
        assertEq "NS desc list status" StatusSuccess cqe3.Status
        let dl = host.ReadBytes(IdBufAddr, 32)
        assertEq "Desc EUI64 NIDT" 1uy dl.[0]
        assertEq "Desc NGUID NIDT" 2uy dl.[12]

        // SET_FEATURES / GET_FEATURES
        let cqeQ = drv.Exec(aq, AdminSetFeatures, 0u, 0UL, 0UL, uint32 FeatNumberOfQueues, 0x00030003u, 0u)
        assertEq "SetFeat #Queues" StatusSuccess cqeQ.Status
        assertEq "SetFeat #Queues DW0" 0x00030003u cqeQ.Dw0
        let cqeVwcSet = drv.Exec(aq, AdminSetFeatures, 0u, 0UL, 0UL, uint32 FeatVolatileWriteCache, 0u, 0u)
        assertEq "SetFeat VWC=0" StatusSuccess cqeVwcSet.Status
        let cqeVwcGet = drv.Exec(aq, AdminGetFeatures, 0u, 0UL, 0UL, uint32 FeatVolatileWriteCache, 0u, 0u)
        assertEq "GetFeat VWC=0" 0u cqeVwcGet.Dw0)

    runTest "Multi-queue I/O with MSI-X vectors, PBA mask/unmask, phase-bit wrap-around, and queue deletion rules" (fun () ->
        let host, ctrl, drv = createFresh ()
        host.SetIrqMode IrqModeMsix
        let aq = enablePciAndCtrl host drv AsqAddr AcqAddr 16
        // Enable MSI-X in PCI config space (cap at 0x70, MsgCtrl bit 15)
        drv.CfgW(PciCapMsixOff + 2, 2, 0x8000u)

        // Create IO CQ1 (IV=1) + SQ1, CQ2 (IV=2) + SQ2
        assertEq "Create CQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoCq, 0u, IoCq1Addr, 0UL, ((7u <<< 16) ||| 1u), ((1u <<< 16) ||| 3u), 0u)).Status
        assertEq "Create SQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoSq, 0u, IoSq1Addr, 0UL, ((7u <<< 16) ||| 1u), ((1u <<< 16) ||| 1u), 0u)).Status
        assertEq "Create CQ2" StatusSuccess (drv.Exec(aq, AdminCreateIoCq, 0u, IoCq2Addr, 0UL, ((7u <<< 16) ||| 2u), ((2u <<< 16) ||| 3u), 0u)).Status
        assertEq "Create SQ2" StatusSuccess (drv.Exec(aq, AdminCreateIoSq, 0u, IoSq2Addr, 0UL, ((7u <<< 16) ||| 2u), ((2u <<< 16) ||| 1u), 0u)).Status
        assertEq "Active IO SQs" 2 ctrl.ActiveIoSqCount
        assertEq "Active IO CQs" 2 ctrl.ActiveIoCqCount

        let q1 = DriverQueue(1, IoSq1Addr, IoCq1Addr, 8)
        let q2 = DriverQueue(2, IoSq2Addr, IoCq2Addr, 8)

        // Vectors start masked per PCIe spec: submitting sets PBA bit 1 without raising IRQ
        host.ClearIrqs()
        let flushCqe = drv.Exec(q1, IoFlush, 1u, 0UL, 0UL, 0u, 0u, 0u)
        assertEq "Masked flush ok" StatusSuccess flushCqe.Status
        assertEq "No IRQ while vec 1 masked" 0 host.RaisedIrqs.Count
        assertEq "PBA bit 1 latched" 0x2u (drv.R32 (int MsixPbaOff) &&& 0x2u)

        // Unmask MSI-X vector 1 and vector 2 in the BAR0 MSI-X table
        drv.W32 (int MsixTableOff + 1 * 16 + 12) 0u
        assertEq "PBA bit 1 cleared on unmask" 0u (drv.R32 (int MsixPbaOff) &&& 0x2u)
        assertEq "Pending vec 1 raised on unmask" 1 host.RaisedIrqs.Count
        assertEq "Raised vec was 1" 1 host.RaisedIrqs.[0]
        drv.W32 (int MsixTableOff + 2 * 16 + 12) 0u

        // Wrap queue 1 twice (20 writes + reads) to verify phase bit toggles 1 -> 0 -> 1
        host.ClearIrqs()
        for i in 0 .. 19 do
            let pat = makePattern i 512
            host.WriteBytes(DataBaseAddr, pat)
            let cqeW = drv.Exec(q1, IoWrite, 1u, DataBaseAddr, 0UL, uint32 i, 0u, 0u)
            assertEq ("Q1 write " + string i) StatusSuccess cqeW.Status
            let cqeR = drv.Exec(q2, IoRead, 1u, DataBaseAddr + 0x1000UL, 0UL, uint32 i, 0u, 0u)
            assertEq ("Q2 read " + string i) StatusSuccess cqeR.Status
            let got = host.ReadBytes(DataBaseAddr + 0x1000UL, 512)
            assertEq ("Roundtrip byte " + string i) pat got

        let mutable vec1 = 0
        let mutable vec2 = 0
        for v in host.RaisedIrqs do
            if v = 1 then vec1 <- vec1 + 1
            elif v = 2 then vec2 <- vec2 + 1
        assertEq "MSI-X vec 1 count" 20 vec1
        assertEq "MSI-X vec 2 count" 20 vec2

        // Cannot delete CQ2 while SQ2 is still bound
        assertEq "Delete CQ2 busy" StatusInvalidQueueDeletion (drv.Exec(aq, AdminDeleteIoCq, 0u, 0UL, 0UL, 2u, 0u, 0u)).Status
        assertEq "Delete SQ2 ok" StatusSuccess (drv.Exec(aq, AdminDeleteIoSq, 0u, 0UL, 0UL, 2u, 0u, 0u)).Status
        assertEq "Delete CQ2 ok" StatusSuccess (drv.Exec(aq, AdminDeleteIoCq, 0u, 0UL, 0UL, 2u, 0u, 0u)).Status
        assertEq "Active IO SQs after delete" 1 ctrl.ActiveIoSqCount)

    runTest "Scatter-gather DMA: direct PRP2 (8 KiB), multi-page PRP list (64 KiB), and chained PRP list" (fun () ->
        let host, _, drv = createFresh ()
        let aq = enablePciAndCtrl host drv AsqAddr AcqAddr 16
        assertEq "Create CQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoCq, 0u, IoCq1Addr, 0UL, ((15u <<< 16) ||| 1u), 1u, 0u)).Status
        assertEq "Create SQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoSq, 0u, IoSq1Addr, 0UL, ((15u <<< 16) ||| 1u), ((1u <<< 16) ||| 1u), 0u)).Status
        let q1 = DriverQueue(1, IoSq1Addr, IoCq1Addr, 16)

        // 1) 8 KiB via PRP1 + direct PRP2 (non-contiguous pages)
        let p8k = makePattern 77 8192
        let pageA = DataBaseAddr
        let pageB = DataBaseAddr + 0x10000UL
        host.WriteBytes(pageA, p8k.[0 .. 4095])
        host.WriteBytes(pageB, p8k.[4096 .. 8191])
        assertEq "8 KiB write" StatusSuccess (drv.Exec(q1, IoWrite, 1u, pageA, pageB, 100u, 0u, 15u)).Status
        let rdA = DataBaseAddr + 0x20000UL
        let rdB = DataBaseAddr + 0x30000UL
        assertEq "8 KiB read" StatusSuccess (drv.Exec(q1, IoRead, 1u, rdA, rdB, 100u, 0u, 15u)).Status
        assertEq "8 KiB verify first half" p8k.[0 .. 4095] (host.ReadBytes(rdA, 4096))
        assertEq "8 KiB verify second half" p8k.[4096 .. 8191] (host.ReadBytes(rdB, 4096))

        // 2) 64 KiB (16 non-contiguous 4 KiB pages) via PRP list
        let total = 65536
        let p64k = makePattern 123 total
        let wrPages = [| for i in 0 .. 15 -> DataBaseAddr + uint64 (i * 0x2000) |]
        let rdPages = [| for i in 0 .. 15 -> DataBaseAddr + 0x40000UL + uint64 (i * 0x2000) |]
        for i in 0 .. 15 do
            host.WriteBytes(wrPages.[i], p64k.[i * 4096 .. (i + 1) * 4096 - 1])
        for i in 1 .. 15 do
            host.WriteU64(PrpListAddr1 + uint64 ((i - 1) * 8), wrPages.[i])
        assertEq "64 KiB PRP-list write" StatusSuccess (drv.Exec(q1, IoWrite, 1u, wrPages.[0], PrpListAddr1, 200u, 0u, 127u)).Status
        for i in 1 .. 15 do
            host.WriteU64(PrpListAddr2 + uint64 ((i - 1) * 8), rdPages.[i])
        assertEq "64 KiB PRP-list read" StatusSuccess (drv.Exec(q1, IoRead, 1u, rdPages.[0], PrpListAddr2, 200u, 0u, 127u)).Status
        for i in 0 .. 15 do
            assertEq ("64 KiB page " + string i) p64k.[i * 4096 .. (i + 1) * 4096 - 1] (host.ReadBytes(rdPages.[i], 4096))

        // 3) Chained PRP list: start list at end of page (offset 4096 - 24 -> 2 data ptrs + 1 chain ptr)
        let chainLen = 20480 // 5 pages: PRP1 (1) + list1 (2) + list2 (2)
        let pChain = makePattern 205 chainLen
        let cWrPages = [| for i in 0 .. 4 -> 0x200000UL + uint64 (i * 0x2000) |]
        let cRdPages = [| for i in 0 .. 4 -> 0x220000UL + uint64 (i * 0x2000) |]
        for i in 0 .. 4 do
            host.WriteBytes(cWrPages.[i], pChain.[i * 4096 .. (i + 1) * 4096 - 1])
        let list1Tail = 0x180000UL + uint64 (PageSize - 24)
        let list2Head = 0x181000UL
        host.WriteU64(list1Tail + 0UL, cWrPages.[1])
        host.WriteU64(list1Tail + 8UL, cWrPages.[2])
        host.WriteU64(list1Tail + 16UL, list2Head) // chain pointer!
        host.WriteU64(list2Head + 0UL, cWrPages.[3])
        host.WriteU64(list2Head + 8UL, cWrPages.[4])
        assertEq "Chained PRP write" StatusSuccess (drv.Exec(q1, IoWrite, 1u, cWrPages.[0], list1Tail, 400u, 0u, 39u)).Status

        let rList1Tail = 0x182000UL + uint64 (PageSize - 24)
        let rList2Head = 0x183000UL
        host.WriteU64(rList1Tail + 0UL, cRdPages.[1])
        host.WriteU64(rList1Tail + 8UL, cRdPages.[2])
        host.WriteU64(rList1Tail + 16UL, rList2Head)
        host.WriteU64(rList2Head + 0UL, cRdPages.[3])
        host.WriteU64(rList2Head + 8UL, cRdPages.[4])
        assertEq "Chained PRP read" StatusSuccess (drv.Exec(q1, IoRead, 1u, cRdPages.[0], rList1Tail, 400u, 0u, 39u)).Status
        for i in 0 .. 4 do
            assertEq ("Chained page " + string i) pChain.[i * 4096 .. (i + 1) * 4096 - 1] (host.ReadBytes(cRdPages.[i], 4096)))

    runTest "WRITE_ZEROES, DATASET_MANAGEMENT (deallocate), NUSE tracking, FLUSH, and CC.SHN" (fun () ->
        let host, ctrl, drv = createFresh ()
        let aq = enablePciAndCtrl host drv AsqAddr AcqAddr 16
        assertEq "Create CQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoCq, 0u, IoCq1Addr, 0UL, ((15u <<< 16) ||| 1u), 1u, 0u)).Status
        assertEq "Create SQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoSq, 0u, IoSq1Addr, 0UL, ((15u <<< 16) ||| 1u), ((1u <<< 16) ||| 1u), 0u)).Status
        let q1 = DriverQueue(1, IoSq1Addr, IoCq1Addr, 16)

        // Write 8 blocks at LBA 10..17
        let pat = makePattern 55 (8 * 512)
        host.WriteBytes(DataBaseAddr, pat)
        assertEq "Write 8 blks" StatusSuccess (drv.Exec(q1, IoWrite, 1u, DataBaseAddr, 0UL, 10u, 0u, 7u)).Status
        assertEq "Identify NS1" StatusSuccess (drv.Exec(aq, AdminIdentify, 1u, IdBufAddr, 0UL, uint32 CnsNamespace, 0u, 0u)).Status
        assertEq "NUSE after write" 8UL (host.ReadU64(IdBufAddr + 16UL))

        // WRITE_ZEROES on LBA 10..13 (4 blocks) with DEAC bit (bit 25)
        assertEq "WriteZeroes" StatusSuccess (drv.Exec(q1, IoWriteZeroes, 1u, 0UL, 0UL, 10u, 0u, 3u ||| (1u <<< 25))).Status
        assertEq "Read after WZ" StatusSuccess (drv.Exec(q1, IoRead, 1u, DataBaseAddr + 0x4000UL, 0UL, 10u, 0u, 7u)).Status
        let afterWz = host.ReadBytes(DataBaseAddr + 0x4000UL, 8 * 512)
        assertEq "Zeroed first 4 blks" (Array.zeroCreate<byte> (4 * 512)) afterWz.[0 .. 2047]
        assertEq "Preserved last 4 blks" pat.[2048 .. 4095] afterWz.[2048 .. 4095]
        assertEq "Identify NS1 after WZ" StatusSuccess (drv.Exec(aq, AdminIdentify, 1u, IdBufAddr, 0UL, uint32 CnsNamespace, 0u, 0u)).Status
        assertEq "NUSE after WZ+DEAC" 4UL (host.ReadU64(IdBufAddr + 16UL))

        // DATASET_MANAGEMENT deallocate LBA 14..17 (4 blocks)
        let dsm = Array.zeroCreate<byte> 16
        writeU32 dsm 4 4u
        writeU64 dsm 8 14UL
        host.WriteBytes(DataBaseAddr, dsm)
        assertEq "DSM dealloc" StatusSuccess (drv.Exec(q1, IoDatasetMgmt, 1u, DataBaseAddr, 0UL, 0u, 0x4u, 0u)).Status
        assertEq "Identify NS1 after DSM" StatusSuccess (drv.Exec(aq, AdminIdentify, 1u, IdBufAddr, 0UL, uint32 CnsNamespace, 0u, 0u)).Status
        assertEq "NUSE after DSM" 0UL (host.ReadU64(IdBufAddr + 16UL))

        // FLUSH
        let fBefore = ctrl.FlushCount
        assertEq "Flush" StatusSuccess (drv.Exec(q1, IoFlush, 1u, 0UL, 0UL, 0u, 0u, 0u)).Status
        assertEq "FlushCount++" (fBefore + 1UL) ctrl.FlushCount

        // CC.SHN normal shutdown
        drv.W32 RegCc ((4u <<< 20) ||| (6u <<< 16) ||| CcShnNormal ||| CcEn)
        assertEq "CSTS.SHST complete" CstsShstComplete (drv.R32 RegCsts &&& CstsShstMask))

    runTest "SMART/Health log (0x02), Error Info log (0x01), FW Slot log (0x03)" (fun () ->
        let host, ctrl, drv = createFresh ()
        let aq = enablePciAndCtrl host drv AsqAddr AcqAddr 16
        assertEq "Create CQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoCq, 0u, IoCq1Addr, 0UL, ((15u <<< 16) ||| 1u), 1u, 0u)).Status
        assertEq "Create SQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoSq, 0u, IoSq1Addr, 0UL, ((15u <<< 16) ||| 1u), ((1u <<< 16) ||| 1u), 0u)).Status
        let q1 = DriverQueue(1, IoSq1Addr, IoCq1Addr, 16)

        // Generate 3 writes, 2 reads, and 1 media error
        assertEq "W1" StatusSuccess (drv.Exec(q1, IoWrite, 1u, DataBaseAddr, 0UL, 0u, 0u, 7u)).Status
        assertEq "W2" StatusSuccess (drv.Exec(q1, IoWrite, 1u, DataBaseAddr, 0UL, 8u, 0u, 7u)).Status
        assertEq "W3" StatusSuccess (drv.Exec(q1, IoWrite, 1u, DataBaseAddr, 0UL, 16u, 0u, 7u)).Status
        assertEq "R1" StatusSuccess (drv.Exec(q1, IoRead, 1u, DataBaseAddr, 0UL, 0u, 0u, 7u)).Status
        assertEq "R2" StatusSuccess (drv.Exec(q1, IoRead, 1u, DataBaseAddr, 0UL, 8u, 0u, 7u)).Status
        ctrl.InjectFault(MediaError, IoRead)
        assertEq "Injected MediaError" StatusUnrecoveredReadError (drv.Exec(q1, IoRead, 1u, DataBaseAddr, 0UL, 0u, 0u, 0u)).Status

        // GET_LOG_PAGE LID=0x02 (512 bytes = 128 dwords -> NUMDL=127)
        let cdw10 = uint32 LogSmartHealth ||| (127u <<< 16)
        assertEq "GetLog SMART" StatusSuccess (drv.Exec(aq, AdminGetLogPage, 0xFFFFFFFFu, IdBufAddr, 0UL, cdw10, 0u, 0u)).Status
        let smart = host.ReadBytes(IdBufAddr, 512)
        assertEq "Temp 310K" 310us (readU16 smart 1)
        assertEq "Available Spare" 100uy smart.[3]
        assertEq "DataUnitsRead" 1UL (readU64 smart 32)
        assertEq "DataUnitsWritten" 1UL (readU64 smart 48)
        assertEq "HostReadCmds" 2UL (readU64 smart 64)
        assertEq "HostWriteCmds" 3UL (readU64 smart 80)
        assertEq "PowerCycles" 1UL (readU64 smart 112)
        assertEq "MediaErrors" 1UL (readU64 smart 160)
        assertEq "ErrLogEntries" 1UL (readU64 smart 176)

        // GET_LOG_PAGE LID=0x01 Error Info
        assertEq "GetLog ErrorInfo" StatusSuccess (drv.Exec(aq, AdminGetLogPage, 0xFFFFFFFFu, IdBufAddr, 0UL, uint32 LogErrorInfo ||| (15u <<< 16), 0u, 0u)).Status
        let errLog = host.ReadBytes(IdBufAddr, 64)
        assertEq "ErrLog seq" 1UL (readU64 errLog 0)
        assertEq "ErrLog NSID" 1u (readU32 errLog 24)

        // GET_LOG_PAGE LID=0x03 FW Slot
        assertEq "GetLog FwSlot" StatusSuccess (drv.Exec(aq, AdminGetLogPage, 0xFFFFFFFFu, IdBufAddr, 0UL, uint32 LogFwSlot ||| (127u <<< 16), 0u, 0u)).Status
        let fw = host.ReadBytes(IdBufAddr, 512)
        assertEq "Active FW slot" 1uy fw.[0]
        assertEq "FW rev" "1.4.0RBT" (readAscii fw 8 8))

    runTest "Fault injection (media, invalid LBA, DMA error, admin timeout + ABORT) & control channel" (fun () ->
        let host, ctrl, drv = createFresh ()
        let aq = enablePciAndCtrl host drv AsqAddr AcqAddr 16
        assertEq "Create CQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoCq, 0u, IoCq1Addr, 0UL, ((15u <<< 16) ||| 1u), 1u, 0u)).Status
        assertEq "Create SQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoSq, 0u, IoSq1Addr, 0UL, ((15u <<< 16) ||| 1u), ((1u <<< 16) ||| 1u), 0u)).Status
        let q1 = DriverQueue(1, IoSq1Addr, IoCq1Addr, 16)

        // Real out-of-range LBA
        assertEq "OOB LBA" StatusLbaOutOfRange (drv.Exec(q1, IoRead, 1u, DataBaseAddr, 0UL, 9000u, 0u, 0u)).Status

        // Injected InvalidLba
        assertEq "ctl lba" 0 (ctrl.HandleControl("fault lba"))
        assertEq "Injected InvalidLba" StatusLbaOutOfRange (drv.Exec(q1, IoRead, 1u, DataBaseAddr, 0UL, 0u, 0u, 0u)).Status

        // Injected MediaError on Write
        assertEq "ctl media" 0 (ctrl.HandleControl("fault media"))
        assertEq "Injected WriteFault" StatusWriteFault (drv.Exec(q1, IoWrite, 1u, DataBaseAddr, 0UL, 0u, 0u, 0u)).Status

        // Injected DmaError on Admin Identify
        assertEq "ctl dma" 0 (ctrl.HandleControl("fault dma"))
        assertEq "Injected DmaError" StatusDataTransferError (drv.Exec(aq, AdminIdentify, 0u, IdBufAddr, 0UL, uint32 CnsController, 0u, 0u)).Status

        // Injected AdminTimeout -> no CQE posted -> ABORT cancels it!
        assertEq "ctl admin-timeout" 0 (ctrl.HandleControl("fault admin-timeout"))
        let stuckCid = drv.Submit(aq, AdminIdentify, 0u, IdBufAddr, 0UL, uint32 CnsController, 0u, 0u)
        assertTrue "No CQE posted on timeout" (drv.TryReap(aq).IsNone)
        assertEq "Pending admin count" 1 ctrl.PendingAdminCount

        let abortCid = drv.Submit(aq, AdminAbort, 0u, 0UL, 0UL, uint32 stuckCid <<< 16, 0u, 0u)
        let c1 = drv.Reap(aq)
        let c2 = drv.Reap(aq)
        assertEq "Aborted cmd CID" stuckCid c1.Cid
        assertEq "Aborted cmd status" StatusAbortedHost c1.Status
        assertEq "Abort cmd CID" abortCid c2.Cid
        assertEq "Abort cmd DW0=0 (aborted)" 0u c2.Dw0
        assertEq "Pending admin cleared" 0 ctrl.PendingAdminCount

        assertEq "ctl status" 0 (ctrl.HandleControl("status"))
        assertEq "ctl clear" 0 (ctrl.HandleControl("fault clear")))

    runTest "INTx level-triggered interrupt assert, INTMS mask, and CQ head deassert" (fun () ->
        let host, ctrl, drv = createFresh ()
        host.SetIrqMode IrqModeIntx
        let aq = enablePciAndCtrl host drv AsqAddr AcqAddr 16
        assertTrue "INTx deasserted initially" (not host.IntxLevel)

        let _ = drv.Submit(aq, AdminIdentify, 0u, IdBufAddr, 0UL, uint32 CnsController, 0u, 0u)
        assertTrue "INTx asserted on pending CQE" host.IntxLevel

        // Mask vector 0 via INTMS
        drv.W32 RegIntms 1u
        assertTrue "INTx masked via INTMS" (not host.IntxLevel)

        // Unmask via INTMC -> re-asserted because CQE still unreaped
        drv.W32 RegIntmc 1u
        assertTrue "INTx re-asserted via INTMC" host.IntxLevel

        // Reap CQE (writes CQ0 head doorbell) -> deasserts INTx
        let cqe = drv.Reap(aq)
        assertEq "Identify ok" StatusSuccess cqe.Status
        assertTrue "INTx deasserted after CQ head doorbell" (not host.IntxLevel)
        assertTrue "Controller passed" ctrl.Passed)

    runTest "CC.EN 1->0 controller reset recovery preserves namespace data" (fun () ->
        let host, ctrl, drv = createFresh ()
        let aq = enablePciAndCtrl host drv AsqAddr AcqAddr 16
        assertEq "Create CQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoCq, 0u, IoCq1Addr, 0UL, ((15u <<< 16) ||| 1u), 1u, 0u)).Status
        assertEq "Create SQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoSq, 0u, IoSq1Addr, 0UL, ((15u <<< 16) ||| 1u), ((1u <<< 16) ||| 1u), 0u)).Status
        let q1 = DriverQueue(1, IoSq1Addr, IoCq1Addr, 16)

        // Write 16 KiB pattern to LBA 50
        let pat = makePattern 99 16384
        let listAddr = PrpListAddr1
        for i in 0 .. 3 do
            host.WriteBytes(DataBaseAddr + uint64 (i * 4096), pat.[i * 4096 .. (i + 1) * 4096 - 1])
        for i in 1 .. 3 do
            host.WriteU64(listAddr + uint64 ((i - 1) * 8), DataBaseAddr + uint64 (i * 4096))
        assertEq "Pre-reset write" StatusSuccess (drv.Exec(q1, IoWrite, 1u, DataBaseAddr, listAddr, 50u, 0u, 31u)).Status

        // Also hold a timed-out admin command to verify reset cleans it up
        ctrl.InjectFault(AdminTimeout)
        let _ = drv.Submit(aq, AdminIdentify, 0u, IdBufAddr, 0UL, uint32 CnsController, 0u, 0u)
        assertEq "Pending admin before reset" 1 ctrl.PendingAdminCount

        // CC.EN 1 -> 0 reset
        let resetsBefore = ctrl.ResetCount
        drv.W32 RegCc 0u
        assertEq "CSTS.RDY=0 after reset" 0u (drv.R32 RegCsts &&& CstsRdy)
        assertEq "IO SQs cleared" 0 ctrl.ActiveIoSqCount
        assertEq "IO CQs cleared" 0 ctrl.ActiveIoCqCount
        assertEq "Pending admin cleared" 0 ctrl.PendingAdminCount
        assertEq "ResetCount++" (resetsBefore + 1UL) ctrl.ResetCount

        // Re-enable controller & recreate IO queue 1
        let aq2 = enablePciAndCtrl host drv AsqAddr AcqAddr 16
        assertEq "Recreate CQ1" StatusSuccess (drv.Exec(aq2, AdminCreateIoCq, 0u, IoCq1Addr, 0UL, ((15u <<< 16) ||| 1u), 1u, 0u)).Status
        assertEq "Recreate SQ1" StatusSuccess (drv.Exec(aq2, AdminCreateIoSq, 0u, IoSq1Addr, 0UL, ((15u <<< 16) ||| 1u), ((1u <<< 16) ||| 1u), 0u)).Status
        host.ZeroRange(IoSq1Addr, 16 * SqeSize)
        host.ZeroRange(IoCq1Addr, 16 * CqeSize)
        let q1After = DriverQueue(1, IoSq1Addr, IoCq1Addr, 16)

        // Read back 16 KiB and confirm persistence across reset
        let rdBase = DataBaseAddr + 0x20000UL
        let rdList = PrpListAddr2
        for i in 1 .. 3 do
            host.WriteU64(rdList + uint64 ((i - 1) * 8), rdBase + uint64 (i * 4096))
        assertEq "Post-reset read" StatusSuccess (drv.Exec(q1After, IoRead, 1u, rdBase, rdList, 50u, 0u, 31u)).Status
        for i in 0 .. 3 do
            assertEq ("Post-reset page " + string i) pat.[i * 4096 .. (i + 1) * 4096 - 1] (host.ReadBytes(rdBase + uint64 (i * 4096), 4096)))

    runTest "Async Event Request (AER): limit, delivery, queued event, Abort, and reset clear" (fun () ->
        let host, ctrl, drv = createFresh ()
        let aq = enablePciAndCtrl host drv AsqAddr AcqAddr 16

        // Submit 4 AERs (AERL = 3 -> 4 outstanding max)
        let aerCids = [| for _ in 1 .. 4 -> drv.Submit(aq, AdminAsyncEventReq, 0u, 0UL, 0UL, 0u, 0u, 0u) |]
        assertTrue "No CQE posted for pending AERs" (drv.TryReap(aq).IsNone)
        assertEq "PendingAerCount = 4" 4 ctrl.PendingAerCount

        // 5th AER exceeds AERL -> immediate completion with 0x0105
        let cqeLimit = drv.Exec(aq, AdminAsyncEventReq, 0u, 0UL, 0UL, 0u, 0u, 0u)
        assertEq "5th AER limit status" StatusAsyncEventReqLimitExceeded cqeLimit.Status
        assertEq "PendingAerCount still 4" 4 ctrl.PendingAerCount

        // Trigger an async event (type=2 Notice, info=0 Namespace Attribute Changed, lid=0x04)
        assertEq "ctl aer" 0 (ctrl.HandleControl("aer 2 0 4"))
        let cqeEvt = drv.Reap(aq)
        assertEq "AER completed CID" aerCids.[0] cqeEvt.Cid
        assertEq "AER status" StatusSuccess cqeEvt.Status
        assertEq "AER DW0 encoding" (2u ||| (0u <<< 8) ||| (4u <<< 16)) cqeEvt.Dw0
        assertEq "PendingAerCount = 3" 3 ctrl.PendingAerCount

        // Abort the 2nd pending AER
        let abortCid = drv.Submit(aq, AdminAbort, 0u, 0UL, 0UL, uint32 aerCids.[1] <<< 16, 0u, 0u)
        let cAborted = drv.Reap(aq)
        let cAbortRes = drv.Reap(aq)
        assertEq "Aborted AER CID" aerCids.[1] cAborted.Cid
        assertEq "Aborted AER status" StatusAbortedHost cAborted.Status
        assertEq "Abort CID" abortCid cAbortRes.Cid
        assertEq "Abort DW0=0" 0u cAbortRes.Dw0
        assertEq "PendingAerCount = 2" 2 ctrl.PendingAerCount

        // Aborting a nonexistent CID returns DW0=1 (not aborted)
        let missRes = drv.Exec(aq, AdminAbort, 0u, 0UL, 0UL, 0xBEEFu <<< 16, 0u, 0u)
        assertEq "Abort miss status" StatusSuccess missRes.Status
        assertEq "Abort miss DW0=1" 1u missRes.Dw0

        // CC.EN 1->0 reset clears remaining pending AERs
        drv.W32 RegCc 0u
        assertEq "PendingAerCount cleared on reset" 0 ctrl.PendingAerCount

        // Trigger event while no AER is pending -> queued and returned on next AER submit
        let aq2 = enablePciAndCtrl host drv AsqAddr AcqAddr 16
        ctrl.TriggerAsyncEvent(1uy, 2uy, 2uy) // Error status, SMART/Health log 0x02
        assertEq "Queued async event = 1" 1 ctrl.PendingAsyncEventCount
        let cqeQueued = drv.Exec(aq2, AdminAsyncEventReq, 0u, 0UL, 0UL, 0u, 0u, 0u)
        assertEq "Queued AER status" StatusSuccess cqeQueued.Status
        assertEq "Queued AER DW0" (1u ||| (2u <<< 8) ||| (2u <<< 16)) cqeQueued.Dw0
        assertEq "Queued async event drained" 0 ctrl.PendingAsyncEventCount)

    runTest "MSI-X Function Mask latches PBA and clearing Function Mask flushes pending IRQ" (fun () ->
        let host, _, drv = createFresh ()
        host.SetIrqMode IrqModeMsix
        let aq = enablePciAndCtrl host drv AsqAddr AcqAddr 16
        // Enable MSI-X (bit 15) + Function Mask (bit 14) = 0xC000
        drv.CfgW(PciCapMsixOff + 2, 2, 0xC000u)
        // Unmask vector 0 in table (Function Mask still holds it)
        drv.W32 (int MsixTableOff + 12) 0u

        host.ClearIrqs()
        let cqe = drv.Exec(aq, AdminIdentify, 0u, IdBufAddr, 0UL, uint32 CnsController, 0u, 0u)
        assertEq "Identify ok under Function Mask" StatusSuccess cqe.Status
        assertEq "No IRQ under Function Mask" 0 host.RaisedIrqs.Count
        assertEq "PBA bit 0 set" 1u (drv.R32 (int MsixPbaOff) &&& 1u)

        // Clear Function Mask -> pending vector 0 fires immediately
        drv.CfgW(PciCapMsixOff + 2, 2, 0x8000u)
        assertEq "PBA bit 0 cleared" 0u (drv.R32 (int MsixPbaOff) &&& 1u)
        assertEq "IRQ vec 0 flushed" 1 host.RaisedIrqs.Count
        assertEq "Flushed vec = 0" 0 host.RaisedIrqs.[0])

    runTest "Admin queue doorbell wraparound and phase-bit flip (1->0->1)" (fun () ->
        let host, _, drv = createFresh ()
        let aq = enablePciAndCtrl host drv AsqAddr AcqAddr 8 // small depth = 8
        for i in 0 .. 19 do
            let cqe = drv.Exec(aq, AdminGetFeatures, 0u, 0UL, 0UL, uint32 FeatTempThreshold, 0u, 0u)
            assertEq ("Admin wrap " + string i) StatusSuccess cqe.Status
            assertEq ("Admin temp " + string i) 0x015Eu cqe.Dw0)

    runTest "4 KiB block-size namespace geometry, multi-sector I/O, and boundary OOB LBA errors" (fun () ->
        let host = SimHost(4 * 1024 * 1024)
        let opts =
            { NvmeOptions.Default with
                NamespaceCount = 1
                NamespaceSizeBytes = 1024UL * 4096UL // 1024 x 4 KiB blocks
                BlockSize = 4096
                QueueDepth = 16 }
        let ctrl = NvmeController(host, opts)
        let drv = NvmeDriver(host, ctrl)
        let aq = enablePciAndCtrl host drv AsqAddr AcqAddr 16

        assertEq "ID NS1" StatusSuccess (drv.Exec(aq, AdminIdentify, 1u, IdBufAddr, 0UL, uint32 CnsNamespace, 0u, 0u)).Status
        let ns1 = host.ReadBytes(IdBufAddr, PageSize)
        assertEq "NSZE 1024" 1024UL (readU64 ns1 0)
        assertEq "LBADS 12 (4 KiB)" 12u ((readU32 ns1 128 >>> 16) &&& 0xFFu)

        assertEq "Create CQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoCq, 0u, IoCq1Addr, 0UL, ((15u <<< 16) ||| 1u), 1u, 0u)).Status
        assertEq "Create SQ1" StatusSuccess (drv.Exec(aq, AdminCreateIoSq, 0u, IoSq1Addr, 0UL, ((15u <<< 16) ||| 1u), ((1u <<< 16) ||| 1u), 0u)).Status
        let q1 = DriverQueue(1, IoSq1Addr, IoCq1Addr, 16)

        // Write & read 2 x 4 KiB blocks at the very end (LBA 1022..1023)
        let pat = makePattern 41 8192
        host.WriteBytes(DataBaseAddr, pat.[0 .. 4095])
        host.WriteBytes(DataBaseAddr + 0x2000UL, pat.[4096 .. 8191])
        assertEq "4K tail write" StatusSuccess (drv.Exec(q1, IoWrite, 1u, DataBaseAddr, DataBaseAddr + 0x2000UL, 1022u, 0u, 1u)).Status
        assertEq "4K tail read" StatusSuccess (drv.Exec(q1, IoRead, 1u, DataBaseAddr + 0x4000UL, DataBaseAddr + 0x6000UL, 1022u, 0u, 1u)).Status
        assertEq "4K blk 1022" pat.[0 .. 4095] (host.ReadBytes(DataBaseAddr + 0x4000UL, 4096))
        assertEq "4K blk 1023" pat.[4096 .. 8191] (host.ReadBytes(DataBaseAddr + 0x6000UL, 4096))

        // Exact boundary OOB checks: straddling end, at end, and uint64 max
        let c1 = drv.Exec(q1, IoRead, 1u, DataBaseAddr, DataBaseAddr + 0x2000UL, 1023u, 0u, 1u)
        assertEq "OOB straddle status (SCT=0, SC=0x80)" (packStatus SctGeneric 0x80) c1.Status
        let c2 = drv.Exec(q1, IoWrite, 1u, DataBaseAddr, 0UL, 1024u, 0u, 0u)
        assertEq "OOB at blockCount status" (packStatus SctGeneric 0x80) c2.Status
        let c3 = drv.Exec(q1, IoRead, 1u, DataBaseAddr, 0UL, 0xFFFFFFFFu, 0xFFFFFFFFu, 0u)
        assertEq "OOB UINT64_MAX status" (packStatus SctGeneric 0x80) c3.Status
        assertEq "ErrorLog count = 3" 3UL ctrl.ErrorLogCount)

    printfn "Summary: %d passed, %d failed" passed failed
    if failed > 0 then 1 else 0
