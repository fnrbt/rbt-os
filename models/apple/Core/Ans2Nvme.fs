namespace FakeApple

open System
open System.Text

/// Apple ANS2 NVMe Controller (`apple,t8103-nvme-ans2`, `apple,nvme-ans2`) with:
/// - RTKit coprocessor boot & IOREPORT buffer allocation (exercising SART!)
/// - Linear Submission Queues (tag-indexed SQEs + NVMMU 128-byte TCBs)
/// - Full 16 KB DART IOMMU translation on EVERY DMA read/write (SQ, CQ, TCB, PRP1/2/list, Data!)
type AppleAns2NvmeModel(host: IHost, mbox: AppleAscMailbox, dart: AppleDartModel, sart: AppleSartModel, setNvmeIrq: bool -> unit) =
    let dartSid = 0
    let lbaSize = 512UL
    let lbaShift = 9
    let sectorCount = max 2048UL (host.DiskSize / lbaSize)

    // RTKit EP0 (MGMT) + EP4 (IOREPORT -> triggers SART allowlist registration!)
    let rtkit = RtkitEngine("ans2", mbox, (1u <<< 0) ||| (1u <<< 4), 0u, true)

    let mutable coprocCpuCtrl = 0u
    let mutable bootStatus = 0u
    let mutable linearSqCtrl = 0u
    let mutable maxPendCmds = 0u
    let mutable nvmmuNumTcbs = 0u
    let mutable nvmmuAsqTcbBase = 0UL
    let mutable nvmmuIosqTcbBase = 0UL

    // Standard NVMe controller registers
    let mutable intms = 0u
    let mutable cc = 0u
    let mutable csts = 0u
    let mutable aqa = 0u
    let mutable asqBase = 0UL
    let mutable acqBase = 0UL

    // Queue state (Admin Q0 and IO Q1)
    let mutable acqHead = 0us
    let mutable acqTail = 0us
    let mutable acqPhase = 1us
    let mutable ioSqBase = 0UL
    let mutable ioSqDepth = 64us
    let mutable ioCqBase = 0UL
    let mutable ioCqDepth = 64us
    let mutable ioCqHead = 0us
    let mutable ioCqTail = 0us
    let mutable ioCqPhase = 1us

    // Stats
    let mutable adminCmds = 0UL
    let mutable ioReads = 0UL
    let mutable ioWrites = 0UL
    let mutable sectorsRead = 0UL
    let mutable sectorsWritten = 0UL
    let mutable dartDmaOps = 0UL
    let mutable dartFaultsHit = 0UL
    let mutable sartCheckedOk = false

    let ctrlPageSize () =
        let mps = int ((cc >>> 7) &&& 0xFu)
        1UL <<< (12 + mps)

    let updateIrq () =
        let pending = (acqTail <> acqHead) || (ioCqTail <> ioCqHead)
        setNvmeIrq (pending && (intms &&& 1u) = 0u)

    /// Perform a DMA read through DART 16 KB page tables (splitting across 16 KB page boundaries).
    let dartDmaRead (iova: uint64) (buf: byte[]) (bufOff: int) (len: int) : bool =
        let mutable rem = len
        let mutable curIova = iova
        let mutable curOff = bufOff
        let mutable ok = true
        while rem > 0 && ok do
            let pageOff = int (curIova &&& 0x3FFFUL)
            let chunk = min rem (0x4000 - pageOff)
            match dart.Translate(dartSid, curIova, false) with
            | Some paddr ->
                dartDmaOps <- dartDmaOps + 1UL
                if not (host.DmaRead(paddr, buf, curOff, chunk)) then ok <- false
            | None ->
                dartFaultsHit <- dartFaultsHit + 1UL
                ok <- false
            curIova <- curIova + uint64 chunk
            curOff <- curOff + chunk
            rem <- rem - chunk
        ok

    /// Perform a DMA write through DART 16 KB page tables (splitting across 16 KB page boundaries).
    let dartDmaWrite (iova: uint64) (buf: byte[]) (bufOff: int) (len: int) : bool =
        let mutable rem = len
        let mutable curIova = iova
        let mutable curOff = bufOff
        let mutable ok = true
        while rem > 0 && ok do
            let pageOff = int (curIova &&& 0x3FFFUL)
            let chunk = min rem (0x4000 - pageOff)
            match dart.Translate(dartSid, curIova, true) with
            | Some paddr ->
                dartDmaOps <- dartDmaOps + 1UL
                if not (host.DmaWrite(paddr, buf, curOff, chunk)) then ok <- false
            | None ->
                dartFaultsHit <- dartFaultsHit + 1UL
                ok <- false
            curIova <- curIova + uint64 chunk
            curOff <- curOff + chunk
            rem <- rem - chunk
        ok

    /// Transfer `totalBytes` between `buf` and guest memory described by NVMe PRP1 / PRP2.
    let prpTransfer (prp1: uint64) (prp2: uint64) (buf: byte[]) (totalBytes: int) (toGuest: bool) : bool =
        let pgSz = ctrlPageSize ()
        let pgMask = pgSz - 1UL
        let xfer (iova: uint64) (off: int) (len: int) =
            if toGuest then dartDmaWrite iova buf off len
            else dartDmaRead iova buf off len

        let firstOff = int (prp1 &&& pgMask)
        let firstLen = min totalBytes (int pgSz - firstOff)
        if not (xfer prp1 0 firstLen) then false
        else
            let mutable doneBytes = firstLen
            let mutable rem = totalBytes - firstLen
            if rem <= 0 then true
            elif rem <= int pgSz then
                xfer prp2 doneBytes rem
            else
                // PRP2 points to a PRP list of u64 IOVAs (last entry chains if more than 1 page of PRPs)
                let entriesPerPage = int (pgSz / 8UL)
                let mutable listAddr = prp2
                let listBuf = Array.zeroCreate<byte> (int pgSz)
                let mutable ok = true
                while rem > 0 && ok do
                    let listOff = int (listAddr &&& pgMask)
                    let availBytes = int pgSz - listOff
                    let availEntries = availBytes / 8
                    if not (dartDmaRead listAddr listBuf 0 availBytes) then
                        ok <- false
                    else
                        let mutable i = 0
                        while rem > 0 && ok && i < availEntries do
                            let entryAddr = Bytes.rdU64 listBuf (i * 8)
                            if i = availEntries - 1 && rem > int pgSz then
                                // Chain pointer to next PRP list page
                                listAddr <- entryAddr
                                i <- availEntries
                            else
                                let chunk = min rem (int pgSz)
                                if not (xfer entryAddr doneBytes chunk) then ok <- false
                                doneBytes <- doneBytes + chunk
                                rem <- rem - chunk
                                i <- i + 1
                ok

    let postCqe (isAdmin: bool) (sqId: uint16) (sqHead: uint16) (cid: uint16) (result: uint32) (statusCode: uint16) =
        let cqe = Array.zeroCreate<byte> 16
        Bytes.wrU32 cqe 0 result
        Bytes.wrU32 cqe 4 0u
        Bytes.wrU16 cqe 8 sqHead
        Bytes.wrU16 cqe 10 sqId
        Bytes.wrU16 cqe 12 cid
        let phase = if isAdmin then acqPhase else ioCqPhase
        let st = (statusCode <<< 1) ||| (phase &&& 1us)
        Bytes.wrU16 cqe 14 st

        if isAdmin then
            let depth = max 2us (uint16 (((aqa >>> 16) &&& 0xFFFu) + 1u))
            let addr = acqBase + uint64 acqTail * 16UL
            dartDmaWrite addr cqe 0 16 |> ignore
            acqTail <- acqTail + 1us
            if acqTail >= depth then
                acqTail <- 0us
                acqPhase <- acqPhase ^^^ 1us
        else
            let addr = ioCqBase + uint64 ioCqTail * 16UL
            dartDmaWrite addr cqe 0 16 |> ignore
            ioCqTail <- ioCqTail + 1us
            if ioCqTail >= ioCqDepth then
                ioCqTail <- 0us
                ioCqPhase <- ioCqPhase ^^^ 1us
        updateIrq ()

    let writeAsciiPadded (dst: byte[]) (off: int) (len: int) (s: string) =
        for i in 0 .. len - 1 do
            dst.[off + i] <- if i < s.Length then byte s.[i] else byte ' '

    let execAdminCmd (tag: uint32) =
        let sqe = Array.zeroCreate<byte> 64
        if not (dartDmaRead (asqBase + uint64 tag * 64UL) sqe 0 64) then ()
        else
            adminCmds <- adminCmds + 1UL
            let opcode = sqe.[0]
            let cid = Bytes.rdU16 sqe 2
            let nsid = Bytes.rdU32 sqe 4
            let prp1 = Bytes.rdU64 sqe 24
            let prp2 = Bytes.rdU64 sqe 32
            let cdw10 = Bytes.rdU32 sqe 40
            let cdw11 = Bytes.rdU32 sqe 44

            match opcode with
            | 0x06uy -> // IDENTIFY
                let cns = cdw10 &&& 0xFFu
                let idBuf = Array.zeroCreate<byte> 4096
                match cns with
                | 1u -> // Identify Controller
                    Bytes.wrU16 idBuf 0 0x106Bus // Apple VID
                    Bytes.wrU16 idBuf 2 0x106Bus // Apple SSVID
                    writeAsciiPadded idBuf 4 20 "FAKEAPPLE-ANS2-0001"
                    writeAsciiPadded idBuf 24 40 "Apple ANS2 NVMe Virtual Oracle"
                    writeAsciiPadded idBuf 64 8 "1.0"
                    idBuf.[77] <- 5uy // MDTS = 2^5 * 4KB = 128KB
                    Bytes.wrU16 idBuf 78 1us // CNTLID
                    Bytes.wrU32 idBuf 80 0x00010400u // NVMe 1.4.0
                    idBuf.[512] <- 0x66uy // SQES (64B)
                    idBuf.[513] <- 0x44uy // CQES (16B)
                    Bytes.wrU32 idBuf 516 1u // NN = 1 namespace
                    let nqn = Encoding.ASCII.GetBytes("nqn.2026-01.org.rbt-os:fakeapple-ans2\000")
                    Array.Copy(nqn, 0, idBuf, 768, nqn.Length)
                    prpTransfer prp1 prp2 idBuf 4096 true |> ignore
                    postCqe true 0us 0us cid 0u 0us
                | 0u -> // Identify Namespace
                    if nsid = 1u then
                        Bytes.wrU64 idBuf 0 sectorCount // NSZE
                        Bytes.wrU64 idBuf 8 sectorCount // NCAP
                        Bytes.wrU64 idBuf 16 sectorCount // NUSE
                        idBuf.[25] <- 0uy // NLBAF = 0 (1 format)
                        idBuf.[26] <- 0uy // FLBAS = format 0
                        Bytes.wrU32 idBuf 128 (uint32 lbaShift <<< 16) // LBAF0: LBADS = 9 (512B)
                        prpTransfer prp1 prp2 idBuf 4096 true |> ignore
                        postCqe true 0us 0us cid 0u 0us
                    else
                        postCqe true 0us 0us cid 0u 0x000Bus // Invalid Namespace
                | 2u -> // Active Namespace ID List
                    Bytes.wrU32 idBuf 0 1u
                    prpTransfer prp1 prp2 idBuf 4096 true |> ignore
                    postCqe true 0us 0us cid 0u 0us
                | 3u -> // Namespace Identification Descriptor List
                    idBuf.[0] <- 3uy // NIDT = UUID
                    idBuf.[1] <- 16uy // NIDL = 16
                    for i in 0 .. 15 do idBuf.[4 + i] <- byte (0xA0 + i)
                    prpTransfer prp1 prp2 idBuf 4096 true |> ignore
                    postCqe true 0us 0us cid 0u 0us
                | _ ->
                    postCqe true 0us 0us cid 0u 0x0002us // Invalid Field in Command
            | 0x05uy -> // CREATE_IOCQ
                ioCqBase <- prp1
                ioCqDepth <- uint16 ((cdw10 >>> 16) + 1u)
                ioCqHead <- 0us
                ioCqTail <- 0us
                ioCqPhase <- 1us
                postCqe true 0us 0us cid 0u 0us
            | 0x01uy -> // CREATE_IOSQ
                ioSqBase <- prp1
                ioSqDepth <- uint16 ((cdw10 >>> 16) + 1u)
                postCqe true 0us 0us cid 0u 0us
            | 0x00uy | 0x04uy -> // DELETE_IOSQ / DELETE_IOCQ
                postCqe true 0us 0us cid 0u 0us
            | 0x09uy -> // SET_FEATURES
                let fid = cdw10 &&& 0xFFu
                if fid = 0x07u then // Number of Queues -> 0 (1 SQ, 1 CQ)
                    postCqe true 0us 0us cid 0u 0us
                else
                    postCqe true 0us 0us cid 0u 0us
            | 0x0Auy -> // GET_FEATURES
                postCqe true 0us 0us cid 0u 0us
            | 0x02uy -> // GET_LOG_PAGE
                let dwords = ((cdw10 >>> 16) &&& 0xFFFu) + 1u
                let bytes = min 4096 (int (dwords * 4u))
                let z = Array.zeroCreate<byte> bytes
                prpTransfer prp1 prp2 z bytes true |> ignore
                postCqe true 0us 0us cid 0u 0us
            | _ ->
                postCqe true 0us 0us cid 0u 0x0001us // Invalid Command Opcode

    let execIoCmd (tag: uint32) =
        let sqe = Array.zeroCreate<byte> 64
        if not (dartDmaRead (ioSqBase + uint64 tag * 64UL) sqe 0 64) then ()
        else
            let opcode = sqe.[0]
            let cid = Bytes.rdU16 sqe 2
            let prp1 = Bytes.rdU64 sqe 24
            let prp2 = Bytes.rdU64 sqe 32
            let slba = uint64 (Bytes.rdU32 sqe 40) ||| (uint64 (Bytes.rdU32 sqe 44) <<< 32)
            let nlb = uint64 ((Bytes.rdU32 sqe 48 &&& 0xFFFFu) + 1u)
            let totalBytes = int (nlb * lbaSize)

            match opcode with
            | 0x02uy -> // READ
                if slba + nlb > sectorCount then
                    postCqe false 1us 0us cid 0u 0x0080us // LBA Out of Range
                else
                    let buf = Array.zeroCreate<byte> totalBytes
                    if host.DiskRead(slba * lbaSize, buf, totalBytes) && prpTransfer prp1 prp2 buf totalBytes true then
                        ioReads <- ioReads + 1UL
                        sectorsRead <- sectorsRead + nlb
                        postCqe false 1us 0us cid 0u 0us
                    else
                        postCqe false 1us 0us cid 0u 0x0004us // Data Transfer Error
            | 0x01uy -> // WRITE
                if slba + nlb > sectorCount then
                    postCqe false 1us 0us cid 0u 0x0080us
                else
                    let buf = Array.zeroCreate<byte> totalBytes
                    if prpTransfer prp1 prp2 buf totalBytes false && host.DiskWrite(slba * lbaSize, buf, totalBytes) then
                        ioWrites <- ioWrites + 1UL
                        sectorsWritten <- sectorsWritten + nlb
                        postCqe false 1us 0us cid 0u 0us
                    else
                        postCqe false 1us 0us cid 0u 0x0004us
            | 0x00uy -> // FLUSH
                postCqe false 1us 0us cid 0u 0us
            | _ ->
                postCqe false 1us 0us cid 0u 0x0001us

    do
        rtkit.SetIoreportHandler(fun iova sz ->
            if sart.IsAllowed(iova, sz) then sartCheckedOk <- true)

    member _.AdminCmds = adminCmds
    member _.IoReads = ioReads
    member _.IoWrites = ioWrites
    member _.SectorsRead = sectorsRead
    member _.SectorsWritten = sectorsWritten
    member _.DartDmaOps = dartDmaOps
    member _.DartFaultsHit = dartFaultsHit
    member _.SartCheckedOk = sartCheckedOk
    member _.Rtkit = rtkit

    member _.ReadCoproc(off: uint64) : uint64 =
        match off with
        | 0x44UL -> uint64 coprocCpuCtrl
        | _ -> 0UL

    member _.WriteCoproc(off: uint64, value: uint64) =
        let v = uint32 (value &&& 0xFFFFFFFFUL)
        match off with
        | 0x44UL ->
            let wasRun = (coprocCpuCtrl &&& (1u <<< 4)) <> 0u
            coprocCpuCtrl <- v
            let nowRun = (coprocCpuCtrl &&& (1u <<< 4)) <> 0u
            if nowRun && not wasRun then
                bootStatus <- 0xde71ce55u // APPLE_ANS_BOOT_STATUS_OK
                rtkit.Boot()
            elif not nowRun then
                bootStatus <- 0u
        | _ -> ()

    member _.ReadNvme(off: uint64, size: uint32) : uint64 =
        // CAP: MQES=63, CQR=1(bit16), TO=10(bits31:24), DSTRD=0, CSS=NVM(bit37), MPSMIN=0, MPSMAX=2(bits55:52)
        let capVal = 63UL ||| (1UL <<< 16) ||| (10UL <<< 24) ||| (1UL <<< 37) ||| (2UL <<< 52)
        match off with
        | 0x00UL -> if size = 8u then capVal else capVal &&& 0xFFFFFFFFUL
        | 0x04UL -> capVal >>> 32
        | 0x08UL -> 0x00010400UL // VS = 1.4.0
        | 0x0CUL -> uint64 intms
        | 0x10UL -> uint64 intms
        | 0x14UL -> uint64 cc
        | 0x1CUL -> uint64 csts
        | 0x24UL -> uint64 aqa
        | 0x28UL -> if size = 8u then asqBase else asqBase &&& 0xFFFFFFFFUL
        | 0x2CUL -> asqBase >>> 32
        | 0x30UL -> if size = 8u then acqBase else acqBase &&& 0xFFFFFFFFUL
        | 0x34UL -> acqBase >>> 32
        | 0x1210UL -> uint64 maxPendCmds
        | 0x1300UL -> uint64 bootStatus
        | 0x24908UL -> uint64 linearSqCtrl
        | 0x28100UL -> uint64 nvmmuNumTcbs
        | 0x28108UL -> if size = 8u then nvmmuAsqTcbBase else nvmmuAsqTcbBase &&& 0xFFFFFFFFUL
        | 0x2810CUL -> nvmmuAsqTcbBase >>> 32
        | 0x28110UL -> if size = 8u then nvmmuIosqTcbBase else nvmmuIosqTcbBase &&& 0xFFFFFFFFUL
        | 0x28114UL -> nvmmuIosqTcbBase >>> 32
        | 0x28120UL -> 0UL // APPLE_NVMMU_TCB_STAT = 0 (OK)
        | _ -> 0UL

    member _.WriteNvme(off: uint64, value: uint64, size: uint32) =
        let v32 = uint32 (value &&& 0xFFFFFFFFUL)
        match off with
        | 0x0CUL -> intms <- intms ||| v32; updateIrq ()
        | 0x10UL -> intms <- intms &&& (~~~v32); updateIrq ()
        | 0x14UL -> // CC
            cc <- v32
            let en = (v32 &&& 1u) <> 0u
            let shn = (v32 >>> 14) &&& 3u
            if en then
                csts <- (csts &&& (~~~0xCu)) ||| 1u // RDY=1
                if shn <> 0u then csts <- csts ||| (2u <<< 2) // SHST = shutdown complete
            else
                csts <- 0u
                acqHead <- 0us; acqTail <- 0us; acqPhase <- 1us
                ioCqHead <- 0us; ioCqTail <- 0us; ioCqPhase <- 1us
                updateIrq ()
        | 0x24UL -> aqa <- v32
        | 0x28UL ->
            if size = 8u then asqBase <- value
            else asqBase <- (asqBase &&& 0xFFFFFFFF00000000UL) ||| uint64 v32
        | 0x2CUL -> asqBase <- (asqBase &&& 0x00000000FFFFFFFFUL) ||| (uint64 v32 <<< 32)
        | 0x30UL ->
            if size = 8u then acqBase <- value
            else acqBase <- (acqBase &&& 0xFFFFFFFF00000000UL) ||| uint64 v32
        | 0x34UL -> acqBase <- (acqBase &&& 0x00000000FFFFFFFFUL) ||| (uint64 v32 <<< 32)
        | 0x1004UL -> // APPLE_ANS_ACQ_DB
            acqHead <- uint16 (v32 &&& 0xFFFFu)
            updateIrq ()
        | 0x100CUL -> // APPLE_ANS_IOCQ_DB
            ioCqHead <- uint16 (v32 &&& 0xFFFFu)
            updateIrq ()
        | 0x1210UL -> maxPendCmds <- v32
        | 0x24908UL -> linearSqCtrl <- v32
        | 0x2490CUL -> // APPLE_ANS_LINEAR_ASQ_DB (tag!)
            execAdminCmd (v32 &&& 0x3Fu)
        | 0x24910UL -> // APPLE_ANS_LINEAR_IOSQ_DB (tag!)
            execIoCmd (v32 &&& 0x3Fu)
        | 0x28100UL -> nvmmuNumTcbs <- v32
        | 0x28108UL ->
            if size = 8u then nvmmuAsqTcbBase <- value
            else nvmmuAsqTcbBase <- (nvmmuAsqTcbBase &&& 0xFFFFFFFF00000000UL) ||| uint64 v32
        | 0x2810CUL -> nvmmuAsqTcbBase <- (nvmmuAsqTcbBase &&& 0x00000000FFFFFFFFUL) ||| (uint64 v32 <<< 32)
        | 0x28110UL ->
            if size = 8u then nvmmuIosqTcbBase <- value
            else nvmmuIosqTcbBase <- (nvmmuIosqTcbBase &&& 0xFFFFFFFF00000000UL) ||| uint64 v32
        | 0x28114UL -> nvmmuIosqTcbBase <- (nvmmuIosqTcbBase &&& 0x00000000FFFFFFFFUL) ||| (uint64 v32 <<< 32)
        | 0x28118UL -> () // APPLE_NVMMU_TCB_INVAL
        | _ -> ()
