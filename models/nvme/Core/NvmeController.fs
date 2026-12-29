namespace FakeNvme

open System
open System.Collections.Generic
open System.IO
open NvmeRegs

/// Host platform callbacks (DMA, interrupts, virtual clock, logging).
/// Kept free of threads and wall-clock time so QEMU record/replay stays deterministic.
type INvmeHost =
    abstract DmaRead: addr: uint64 * dst: byte[] * offset: int * length: int -> int
    abstract DmaWrite: addr: uint64 * src: byte[] * offset: int * length: int -> int
    abstract IrqRaise: vector: int -> unit
    abstract IrqSetLevel: asserted: bool -> unit
    abstract IrqMode: unit -> int
    abstract MsixVectorMasked: vector: int -> bool
    abstract ClockNowNs: unit -> int64
    abstract Log: message: string -> unit

/// Fault types supported by the controller fault-injection engine.
type NvmeFaultKind =
    | MediaError
    | InvalidLba
    | AdminTimeout
    | DmaError

/// Controller configuration options.
type NvmeOptions =
    { VendorId: uint16
      DeviceId: uint16
      Revision: byte
      SubsysVendorId: uint16
      SubsysDeviceId: uint16
      Serial: string
      Model: string
      Firmware: string
      NamespaceCount: int
      NamespaceSizeBytes: uint64
      BlockSize: int
      MaxIoQueues: int
      QueueDepth: int
      ImagePath: string option
      HostOwnsPciCaps: bool }

    static member Default =
        { VendorId = DefaultVendorId
          DeviceId = DefaultDeviceId
          Revision = DefaultRevision
          SubsysVendorId = DefaultSubsysVendorId
          SubsysDeviceId = DefaultSubsysDeviceId
          Serial = "RBTNVME0000000001"
          Model = "RBT-OS Virtual NVMe 1.4 SSD"
          Firmware = "1.4.0RBT"
          NamespaceCount = 1
          NamespaceSizeBytes = 16UL * 1024UL * 1024UL // 16 MiB default per NS
          BlockSize = 512
          MaxIoQueues = DefaultMaxIoQueues
          QueueDepth = DefaultMqes + 1               // 64 entries
          ImagePath = None
          HostOwnsPciCaps = false }

    static member ParseArgs(argv: string[]) =
        let mutable o = NvmeOptions.Default
        if not (isNull argv) then
            for raw in argv do
                if not (isNull raw) then
                    let s = raw.Trim()
                    if s.StartsWith("--size-mib=", StringComparison.Ordinal) then
                        match UInt64.TryParse(s.Substring(11)) with
                        | true, mib when mib > 0UL && mib <= 1024UL ->
                            o <- { o with NamespaceSizeBytes = mib * 1024UL * 1024UL }
                        | _ -> ()
                    elif s.StartsWith("--block-size=", StringComparison.Ordinal) then
                        match Int32.TryParse(s.Substring(13)) with
                        | true, bs when bs = 512 || bs = 4096 ->
                            o <- { o with BlockSize = bs }
                        | _ -> ()
                    elif s.StartsWith("--namespaces=", StringComparison.Ordinal) then
                        match Int32.TryParse(s.Substring(13)) with
                        | true, n when n >= 1 && n <= 16 ->
                            o <- { o with NamespaceCount = n }
                        | _ -> ()
                    elif s.StartsWith("--queues=", StringComparison.Ordinal) then
                        match Int32.TryParse(s.Substring(9)) with
                        | true, q when q >= 1 && q <= 64 ->
                            o <- { o with MaxIoQueues = q }
                        | _ -> ()
                    elif s.StartsWith("--serial=", StringComparison.Ordinal) then
                        o <- { o with Serial = s.Substring(9) }
                    elif s.StartsWith("--model=", StringComparison.Ordinal) then
                        o <- { o with Model = s.Substring(8) }
                    elif s.StartsWith("--fw=", StringComparison.Ordinal) then
                        o <- { o with Firmware = s.Substring(5) }
                    elif s.StartsWith("--image=", StringComparison.Ordinal) then
                        let p = s.Substring(8)
                        if p.Length > 0 then o <- { o with ImagePath = Some p }
        o

/// Backing storage and allocation tracking for one NVMe namespace.
type private NvmeNamespace(nsid: uint32, blockSize: int, totalBytes: uint64, imagePath: string option) =
    let blockCount = totalBytes / uint64 blockSize
    let byteSize = int (blockCount * uint64 blockSize)
    let data = Array.zeroCreate<byte> byteSize
    let allocBits = Array.zeroCreate<byte> (int ((blockCount + 7UL) / 8UL))
    let mutable allocCount = 0UL
    let mutable dirty = false

    do
        match imagePath with
        | Some path when nsid = 1u && File.Exists(path) ->
            let src = File.ReadAllBytes(path)
            let copyLen = min src.Length data.Length
            Buffer.BlockCopy(src, 0, data, 0, copyLen)
            for b in 0 .. int blockCount - 1 do
                let off = b * blockSize
                let mutable nz = false
                let mutable i = 0
                while not nz && i < blockSize do
                    if data.[off + i] <> 0uy then nz <- true
                    i <- i + 1
                if nz then
                    allocBits.[b >>> 3] <- allocBits.[b >>> 3] ||| (1uy <<< (b &&& 7))
                    allocCount <- allocCount + 1UL
        | _ -> ()

    let setAllocBit (lba: uint64) (allocated: bool) =
        let idx = int lba
        let bi = idx >>> 3
        let mask = 1uy <<< (idx &&& 7)
        let was = (allocBits.[bi] &&& mask) <> 0uy
        if allocated && not was then
            allocBits.[bi] <- allocBits.[bi] ||| mask
            allocCount <- allocCount + 1UL
        elif not allocated && was then
            allocBits.[bi] <- allocBits.[bi] &&& (~~~mask)
            allocCount <- allocCount - 1UL

    member _.Nsid = nsid
    member _.BlockSize = blockSize
    member _.BlockCount = blockCount
    member _.AllocatedBlocks = allocCount

    member _.Read(slba: uint64, count: uint64, dst: byte[]) =
        let off = int (slba * uint64 blockSize)
        let len = int (count * uint64 blockSize)
        Buffer.BlockCopy(data, off, dst, 0, len)

    member _.Write(slba: uint64, count: uint64, src: byte[]) =
        let off = int (slba * uint64 blockSize)
        let len = int (count * uint64 blockSize)
        Buffer.BlockCopy(src, 0, data, off, len)
        let mutable i = 0UL
        while i < count do
            setAllocBit (slba + i) true
            i <- i + 1UL
        dirty <- true

    member _.Zero(slba: uint64, count: uint64, deallocate: bool) =
        let off = int (slba * uint64 blockSize)
        let len = int (count * uint64 blockSize)
        Array.Clear(data, off, len)
        if deallocate then
            let mutable i = 0UL
            while i < count do
                setAllocBit (slba + i) false
                i <- i + 1UL
        dirty <- true

    member _.Flush() =
        if dirty then
            match imagePath with
            | Some path when nsid = 1u ->
                File.WriteAllBytes(path, data)
            | _ -> ()
            dirty <- false

type private NvmeCq =
    { Qid: int
      DmaAddr: uint64
      Size: int
      IrqEnabled: bool
      IrqVector: int
      mutable Head: int
      mutable Tail: int
      mutable Phase: int }

type private NvmeSq =
    { Qid: int
      CqId: int
      DmaAddr: uint64
      Size: int
      mutable Head: int
      mutable Tail: int }

type private FaultEntry =
    { Kind: NvmeFaultKind
      Opcode: byte option
      mutable Remaining: int }

type private HeldAdminCmd =
    { Cid: uint16
      Opcode: byte
      Nsid: uint32 }

type private ErrorLogEntry =
    { ErrorCount: uint64
      SqId: uint16
      CmdId: uint16
      Status: uint16
      Lba: uint64
      Nsid: uint32 }

/// Real PCIe NVMe 1.4 controller hardware model.
/// Compatible with both Linux `nvme.ko` and `rbt-os`'s `drivers/storage/nvme.fs`.
type NvmeController(host: INvmeHost, options: NvmeOptions) =
    let log msg = host.Log msg

    let mqes = max 1 (min 4095 (options.QueueDepth - 1))
    let dstrd = DefaultDstrd
    let capReg = buildCap mqes dstrd DefaultTimeoutUnits
    let maxIoQueues = max 1 (min 64 options.MaxIoQueues)
    let blockSize = if options.BlockSize = 4096 then 4096 else 512
    let nsCount = max 1 (min 16 options.NamespaceCount)
    let nsSizeBytes =
        let minSize = uint64 blockSize * 16UL
        if options.NamespaceSizeBytes < minSize then minSize else options.NamespaceSizeBytes

    // PCIe 4 KiB configuration space
    let cfg = Array.zeroCreate<byte> 4096
    let mutable pciBar0Base = 0UL
    let mutable pciBar1Base = 0UL
    let mutable bar0Sizing = false
    let mutable bar1Sizing = false
    let mutable pciCmd = 0us

    // Standalone MSI-X table (16 entries * 16 bytes) and PBA (8 bytes)
    let msixTable = Array.zeroCreate<byte> (int MsixVectors * 16)
    let msixPba = Array.zeroCreate<byte> 8

    // Controller registers
    let mutable intms = 0u
    let mutable cc = 0u
    let mutable csts = 0u
    let mutable aqa = 0u
    let mutable asqBase = 0UL
    let mutable acqBase = 0UL

    // Queues
    let mutable adminSq: NvmeSq option = None
    let mutable adminCq: NvmeCq option = None
    let ioCqs = Dictionary<int, NvmeCq>()
    let ioSqs = Dictionary<int, NvmeSq>()
    let heldAdmin = ResizeArray<HeldAdminCmd>()
    let maxAers = 4 // AERL = 3 (0-based)
    let pendingAers = ResizeArray<uint16>()
    let pendingAsyncEvents = Queue<uint32>()

    // Backing namespaces (1..nsCount)
    let namespaces = Dictionary<uint32, NvmeNamespace>()
    do
        for i in 1 .. nsCount do
            let nsid = uint32 i
            namespaces.[nsid] <- NvmeNamespace(nsid, blockSize, nsSizeBytes, options.ImagePath)

    // Features
    let mutable featArbitration = 0u
    let mutable featPowerMgmt = 0u
    let mutable featTempThreshold = 0x015Eu    // 350 K
    let mutable featErrorRecovery = 0u
    let mutable featVwc = 1u                   // Volatile Write Cache enabled
    let mutable featIrqCoalescing = 0u
    let mutable featWriteAtomicity = 0u
    let mutable featAsyncEventCfg = 0u
    let featIrqVecCfg = Dictionary<int, uint32>()

    // SMART / Health counters & Error log
    let mutable hostReadCmds = 0UL
    let mutable hostWriteCmds = 0UL
    let mutable bytesRead = 0UL
    let mutable bytesWritten = 0UL
    let mutable powerCycles = 1UL
    let mutable unsafeShutdowns = 0UL
    let mutable mediaErrors = 0UL
    let mutable errLogSeq = 0UL
    let mutable flushCount = 0UL
    let mutable resetCount = 0UL
    let mutable totalFaultsTriggered = 0UL
    let mutable intxAsserted = false
    let errorLog = ResizeArray<ErrorLogEntry>()

    // Fault injection queue
    let faults = ResizeArray<FaultEntry>()

    let startNs = host.ClockNowNs()

    // Initialize PCIe configuration space
    let initConfigSpace () =
        Array.Clear(cfg, 0, cfg.Length)
        writeU16 cfg 0x00 options.VendorId
        writeU16 cfg 0x02 options.DeviceId
        writeU16 cfg 0x04 0x0000us             // Command: disabled at reset
        writeU16 cfg 0x06 0x0010us             // Status: Capabilities List present
        cfg.[0x08] <- options.Revision
        cfg.[0x09] <- byte (ClassCodeNvme &&& 0xFFu)
        cfg.[0x0A] <- byte ((ClassCodeNvme >>> 8) &&& 0xFFu)
        cfg.[0x0B] <- byte ((ClassCodeNvme >>> 16) &&& 0xFFu)
        cfg.[0x0E] <- 0x00uy                   // Header Type 0 (endpoint)
        // BAR0: 64-bit non-prefetchable MMIO (bits 2:1 = 10b)
        writeU32 cfg 0x10 0x00000004u
        writeU32 cfg 0x14 0x00000000u
        writeU16 cfg 0x2C options.SubsysVendorId
        writeU16 cfg 0x2E options.SubsysDeviceId
        cfg.[0x34] <- byte PciCapMsixOff       // Capabilities pointer
        cfg.[0x3C] <- 0x00uy                   // Interrupt Line
        cfg.[0x3D] <- 0x01uy                   // Interrupt Pin = INTA#

        // PM Capability at 0x40 -> next 0x80 (PCIe)
        cfg.[PciCapPmOff + 0] <- 0x01uy        // PCI_CAP_ID_PM
        cfg.[PciCapPmOff + 1] <- byte PciCapExpOff
        writeU16 cfg (PciCapPmOff + 2) 0x0003us // PMC: PM spec v1.2
        writeU16 cfg (PciCapPmOff + 4) 0x0000us // PMCSR: D0

        // MSI Capability at 0x50 -> next 0x40 (PM)
        cfg.[PciCapMsiOff + 0] <- 0x05uy       // PCI_CAP_ID_MSI
        cfg.[PciCapMsiOff + 1] <- byte PciCapPmOff
        // 64-bit (bit 7), per-vector masking (bit 8), MMC = 4 (16 vectors)
        writeU16 cfg (PciCapMsiOff + 2) 0x0188us

        // MSI-X Capability at 0x70 -> next 0x50 (MSI)
        cfg.[PciCapMsixOff + 0] <- 0x11uy      // PCI_CAP_ID_MSIX
        cfg.[PciCapMsixOff + 1] <- byte PciCapMsiOff
        writeU16 cfg (PciCapMsixOff + 2) (MsixVectors - 1us)
        writeU32 cfg (PciCapMsixOff + 4) (MsixTableOff ||| uint32 MsixTableBar)
        writeU32 cfg (PciCapMsixOff + 8) (MsixPbaOff ||| uint32 MsixPbaBar)

        // PCIe Express Capability at 0x80 -> next 0x00
        cfg.[PciCapExpOff + 0] <- 0x10uy       // PCI_CAP_ID_EXP
        cfg.[PciCapExpOff + 1] <- 0x00uy       // End of capability list
        writeU16 cfg (PciCapExpOff + 2) 0x0002us // v2, PCIe Endpoint
        writeU32 cfg (PciCapExpOff + 4) 0x10008001u // DevCap: MPS=256B, FLR supported
        writeU16 cfg (PciCapExpOff + 8) 0x0000us // DevCtl
        writeU16 cfg (PciCapExpOff + 10) 0x0000us // DevSta
        writeU32 cfg (PciCapExpOff + 12) 0x00000043u // LinkCap: Gen3 (8 GT/s) x4
        writeU16 cfg (PciCapExpOff + 16) 0x0000us // LinkCtl
        writeU16 cfg (PciCapExpOff + 18) 0x0043us // LinkSta: Gen3 x4 active

        // PCIe Extended Cap at 0x100: Device Serial Number (0x0003)
        writeU32 cfg PcieExtCapDsnOff 0x00010003u // ID=0x0003, Ver=1, Next=0
        writeU32 cfg (PcieExtCapDsnOff + 4) 0x52425431u
        writeU32 cfg (PcieExtCapDsnOff + 8) 0x4E564D45u

        pciBar0Base <- 0UL
        pciBar1Base <- 0UL
        bar0Sizing <- false
        bar1Sizing <- false
        pciCmd <- 0us
        Array.Clear(msixTable, 0, msixTable.Length)
        // Per PCIe spec, all MSI-X vector mask bits default to 1 (masked) at reset
        for i in 0 .. int MsixVectors - 1 do
            writeU32 msixTable (i * 16 + 12) 1u
        Array.Clear(msixPba, 0, msixPba.Length)

    do initConfigSpace ()

    // Helper: check effective IRQ mode
    let effectiveIrqMode () =
        let hm = host.IrqMode()
        if hm = IrqModeMsix || hm = IrqModeMsi then hm
        else
            let msixCtrl = readU16 cfg (PciCapMsixOff + 2)
            let msiCtrl = readU16 cfg (PciCapMsiOff + 2)
            if (msixCtrl &&& 0x8000us) <> 0us then IrqModeMsix
            elif (msiCtrl &&& 0x0001us) <> 0us then IrqModeMsi
            else IrqModeIntx

    let isStandaloneMsixMasked (vector: int) =
        let msixCtrl = readU16 cfg (PciCapMsixOff + 2)
        if (msixCtrl &&& 0x4000us) <> 0us then true // function mask
        elif vector < 0 || vector >= int MsixVectors then true
        else
            let vecCtl = readU32 msixTable (vector * 16 + 12)
            (vecCtl &&& 1u) <> 0u

    let setPbaPending (vector: int) (pending: bool) =
        if vector >= 0 && vector < int MsixVectors then
            let bi = vector >>> 3
            let mask = 1uy <<< (vector &&& 7)
            if pending then msixPba.[bi] <- msixPba.[bi] ||| mask
            else msixPba.[bi] <- msixPba.[bi] &&& (~~~mask)

    let flushPendingMsix () =
        let msixCtrl = readU16 cfg (PciCapMsixOff + 2)
        if (msixCtrl &&& 0x8000us) <> 0us && (msixCtrl &&& 0x4000us) = 0us then
            for vec in 0 .. int MsixVectors - 1 do
                let bi = vec >>> 3
                let mask = 1uy <<< (vec &&& 7)
                if (msixPba.[bi] &&& mask) <> 0uy && not (isStandaloneMsixMasked vec) then
                    msixPba.[bi] <- msixPba.[bi] &&& (~~~mask)
                    host.IrqRaise vec

    let updateIntx () =
        let mode = effectiveIrqMode ()
        let intxDisabled = (pciCmd &&& PciCommandIntxDisable) <> 0us
        let mutable want = false
        if mode = IrqModeIntx && not intxDisabled then
            match adminCq with
            | Some cq when cq.IrqEnabled && cq.Head <> cq.Tail && ((intms &&& (1u <<< (cq.IrqVector &&& 31))) = 0u) ->
                want <- true
            | _ -> ()
            if not want then
                for cq in ioCqs.Values do
                    if cq.IrqEnabled && cq.Head <> cq.Tail && ((intms &&& (1u <<< (cq.IrqVector &&& 31))) = 0u) then
                        want <- true
        if want <> intxAsserted then
            intxAsserted <- want
            host.IrqSetLevel want

    let raiseCqIrq (cq: NvmeCq) =
        if cq.IrqEnabled then
            let mode = effectiveIrqMode ()
            let vec = cq.IrqVector
            match mode with
            | IrqModeMsix ->
                if host.MsixVectorMasked vec || (not options.HostOwnsPciCaps && isStandaloneMsixMasked vec) then
                    setPbaPending vec true
                else
                    setPbaPending vec false
                    host.IrqRaise vec
            | IrqModeMsi ->
                let msiCtrl = readU16 cfg (PciCapMsiOff + 2)
                let mme = int ((msiCtrl >>> 4) &&& 7us)
                let allocVecs = max 1 (1 <<< min 5 mme)
                host.IrqRaise (vec % allocVecs)
            | IrqModeIntx ->
                let intxDisabled = (pciCmd &&& PciCommandIntxDisable) <> 0us
                let masked = (intms &&& (1u <<< (vec &&& 31))) <> 0u
                if not intxDisabled && not masked then
                    updateIntx ()
                    host.IrqRaise vec
            | _ -> ()

    let recordErrorLog (sqId: int) (cid: uint16) (status: int) (lba: uint64) (nsid: uint32) =
        errLogSeq <- errLogSeq + 1UL
        let entry =
            { ErrorCount = errLogSeq
              SqId = uint16 sqId
              CmdId = cid
              Status = uint16 status
              Lba = lba
              Nsid = nsid }
        if errorLog.Count >= 16 then
            errorLog.RemoveAt(0)
        errorLog.Add(entry)

    // Fault matching helper
    let tryConsumeFault (opcode: byte) (predicate: NvmeFaultKind -> bool) : NvmeFaultKind option =
        let mutable found: NvmeFaultKind option = None
        let mutable i = 0
        while found.IsNone && i < faults.Count do
            let f = faults.[i]
            let opMatch =
                match f.Opcode with
                | None -> true
                | Some target -> target = opcode
            if opMatch && predicate f.Kind then
                found <- Some f.Kind
                totalFaultsTriggered <- totalFaultsTriggered + 1UL
                if f.Remaining > 0 then
                    f.Remaining <- f.Remaining - 1
                    if f.Remaining = 0 then faults.RemoveAt(i)
            else
                i <- i + 1
        found

    let busMasterEnabled () =
        (pciCmd &&& PciCommandBusMaster) <> 0us

    // Safe DMA read/write wrappers checking Bus Master Enable
    let dmaRead (addr: uint64) (dst: byte[]) (off: int) (len: int) : bool =
        if not (busMasterEnabled ()) then false
        elif len = 0 then true
        elif addr = 0UL then false
        else host.DmaRead(addr, dst, off, len) = 0

    let dmaWrite (addr: uint64) (src: byte[]) (off: int) (len: int) : bool =
        if not (busMasterEnabled ()) then false
        elif len = 0 then true
        elif addr = 0UL then false
        else host.DmaWrite(addr, src, off, len) = 0

    // Scatter-gather PRP1 / PRP2 / chained multi-page PRP list DMA transfer.
    // When isWriteToDevice = true, reads host memory into `buf`.
    // When isWriteToDevice = false, writes `buf` into host memory.
    let prpTransfer (prp1: uint64) (prp2: uint64) (buf: byte[]) (len: int) (isWriteToDevice: bool) : bool =
        if len = 0 then true
        elif prp1 = 0UL || (prp1 &&& 3UL) <> 0UL then false
        else
            let xfer addr off chunk =
                if isWriteToDevice then dmaRead addr buf off chunk
                else dmaWrite addr buf off chunk

            let firstOffset = int (prp1 &&& 0xFFFUL)
            let firstChunk = min len (PageSize - firstOffset)
            if not (xfer prp1 0 firstChunk) then false
            else
                let mutable pos = firstChunk
                let mutable remLen = len - firstChunk
                if remLen = 0 then true
                elif remLen <= PageSize then
                    // Direct PRP2 page pointer (must be 4 KiB page-aligned)
                    if prp2 = 0UL || (prp2 &&& 0xFFFUL) <> 0UL then false
                    else xfer prp2 pos remLen
                else
                    // PRP2 points to a PRP List page (may chain to subsequent list pages)
                    if prp2 = 0UL || (prp2 &&& 7UL) <> 0UL then false
                    else
                        let listBuf = Array.zeroCreate<byte> PageSize
                        let mutable curListAddr = prp2
                        let mutable chainPages = 0
                        let mutable ok = true
                        while ok && remLen > 0 do
                            chainPages <- chainPages + 1
                            if chainPages > 1024 then
                                ok <- false
                            else
                                let listOff = int (curListAddr &&& 0xFFFUL)
                                let availBytes = PageSize - listOff
                                if availBytes < 8 then
                                    ok <- false
                                elif not (dmaRead curListAddr listBuf 0 availBytes) then
                                    ok <- false
                                else
                                    let entries = availBytes / 8
                                    let mutable idx = 0
                                    let mutable chained = false
                                    while ok && not chained && remLen > 0 && idx < entries do
                                        let entry = readU64 listBuf (idx * 8)
                                        if idx = entries - 1 && remLen > PageSize then
                                            // Last slot in page chains to next PRP list page
                                            if entry = 0UL || (entry &&& 0xFFFUL) <> 0UL then
                                                ok <- false
                                            else
                                                curListAddr <- entry
                                                chained <- true
                                        else
                                            if entry = 0UL || (entry &&& 0xFFFUL) <> 0UL then
                                                ok <- false
                                            else
                                                let chunk = min remLen PageSize
                                                if not (xfer entry pos chunk) then
                                                    ok <- false
                                                else
                                                    pos <- pos + chunk
                                                    remLen <- remLen - chunk
                                        idx <- idx + 1
                                    if ok && not chained && remLen > 0 then
                                        ok <- false
                        ok

    // Post one 16-byte Completion Queue Entry
    let postCqe (cq: NvmeCq) (sqId: int) (sqHead: int) (cid: uint16) (status: int) (dw0: uint32) =
        let cqe = Array.zeroCreate<byte> CqeSize
        writeU32 cqe 0 dw0
        writeU32 cqe 4 0u
        writeU16 cqe 8 (uint16 sqHead)
        writeU16 cqe 10 (uint16 sqId)
        let dw3 =
            uint32 cid
            ||| (uint32 (cq.Phase &&& 1) <<< 16)
            ||| (uint32 (status &&& 0x7FFF) <<< 17)
        writeU32 cqe 12 dw3
        let addr = cq.DmaAddr + uint64 (cq.Tail * CqeSize)
        if not (dmaWrite addr cqe 0 CqeSize) then
            csts <- csts ||| CstsCfs
            log ("fatal: failed to DMA write CQE to qid=" + string cq.Qid + " addr=0x" + addr.ToString("x"))
        else
            let nextTail = cq.Tail + 1
            if nextTail >= cq.Size then
                cq.Tail <- 0
                cq.Phase <- cq.Phase ^^^ 1
            else
                cq.Tail <- nextTail
            raiseCqIrq cq

    // Reset controller runtime state (preserves namespace storage & persistent SMART counters)
    let resetRuntime (fromCcDisable: bool) =
        ioSqs.Clear()
        ioCqs.Clear()
        heldAdmin.Clear()
        pendingAers.Clear()
        pendingAsyncEvents.Clear()
        adminSq <- None
        adminCq <- None
        csts <- 0u
        intms <- 0u
        Array.Clear(msixPba, 0, msixPba.Length)
        if not fromCcDisable then
            cc <- 0u
            aqa <- 0u
            asqBase <- 0UL
            acqBase <- 0UL
        for ns in namespaces.Values do
            ns.Flush()
        if intxAsserted then
            intxAsserted <- false
            host.IrqSetLevel false
        resetCount <- resetCount + 1UL

    let enableController () =
        let css = (cc &&& CcCssMask) >>> 4
        let mps = (cc &&& CcMpsMask) >>> 7
        let iosqes = (cc &&& CcIosqesMask) >>> 16
        let iocqes = (cc &&& CcIocqesMask) >>> 20
        let asqs = int (aqa &&& 0x0FFFu) + 1
        let acqs = int ((aqa >>> 16) &&& 0x0FFFu) + 1
        if css <> 0u || mps > 4u || iosqes <> 6u || iocqes <> 4u ||
           asqs < 2 || acqs < 2 || asqBase = 0UL || acqBase = 0UL then
            csts <- csts ||| CstsCfs
            log "invalid CC/AQA/ASQ/ACQ parameters on enable -> CSTS.CFS=1"
        else
            adminSq <- Some { Qid = 0; CqId = 0; DmaAddr = asqBase; Size = asqs; Head = 0; Tail = 0 }
            adminCq <- Some { Qid = 0; DmaAddr = acqBase; Size = acqs; IrqEnabled = true; IrqVector = 0; Head = 0; Tail = 0; Phase = 1 }
            csts <- (csts &&& ~~~(CstsCfs ||| CstsShstMask)) ||| CstsRdy

    // ------------------------------------------------------------------------
    // Identify builders
    // ------------------------------------------------------------------------
    let buildIdentifyController () =
        let b = Array.zeroCreate<byte> PageSize
        writeU16 b 0 options.VendorId
        writeU16 b 2 options.SubsysVendorId
        writeAsciiPadded b 4 20 options.Serial
        writeAsciiPadded b 24 40 options.Model
        writeAsciiPadded b 64 8 options.Firmware
        b.[72] <- 2uy                          // RAB
        b.[73] <- 0x52uy; b.[74] <- 0x42uy; b.[75] <- 0x54uy // IEEE OUI "RBT"
        b.[76] <- 0uy                          // CMIC
        b.[77] <- 5uy                          // MDTS = 2^5 * 4 KiB = 128 KiB
        writeU16 b 78 1us                      // CNTLID
        writeU32 b 80 Version14                // VER = 1.4.0
        writeU16 b 256 0us                     // OACS
        b.[258] <- 3uy                         // ACL
        b.[259] <- 3uy                         // AERL
        b.[260] <- 0x02uy                      // FRMW (slot 1 read-only)
        b.[261] <- 0x02uy                      // LPA (per-namespace SMART)
        b.[262] <- 15uy                        // ELPE (16 entries, 0-based)
        b.[263] <- 0uy                         // NPSS (1 power state)
        b.[512] <- 0x66uy                      // SQES (64B min/max)
        b.[513] <- 0x44uy                      // CQES (16B min/max)
        writeU16 b 514 (uint16 (mqes + 1))     // MAXCMD
        writeU32 b 516 (uint32 nsCount)        // NN
        writeU16 b 520 0x000Cus                // ONCS: DSM (bit 2) | Write Zeroes (bit 3)
        b.[525] <- 0x01uy                      // VWC present
        let nqn = "nqn.2026-12.dev.rbtos:nvme:" + options.Serial
        let nqnBytes = Text.Encoding.UTF8.GetBytes(nqn)
        let nqnLen = min nqnBytes.Length 255
        Buffer.BlockCopy(nqnBytes, 0, b, 768, nqnLen)
        b

    let buildIdentifyNamespace (ns: NvmeNamespace) =
        let b = Array.zeroCreate<byte> PageSize
        writeU64 b 0 ns.BlockCount             // NSZE
        writeU64 b 8 ns.BlockCount             // NCAP
        writeU64 b 16 ns.AllocatedBlocks       // NUSE
        b.[24] <- 0uy                          // NSFEAT
        b.[25] <- 0uy                          // NLBAF (1 format, 0-based)
        b.[26] <- 0uy                          // FLBAS (format 0)
        // NGUID (16 bytes at 104..119)
        b.[104] <- 0x52uy; b.[105] <- 0x42uy; b.[106] <- 0x54uy; b.[107] <- 0x00uy
        writeU32 b 116 ns.Nsid
        // EUI64 (8 bytes at 120..127)
        b.[120] <- 0x52uy; b.[121] <- 0x42uy; b.[122] <- 0x54uy; b.[123] <- 0x01uy
        writeU32 b 124 ns.Nsid
        // LBAF0 (bytes 128..131): MS=0, LBADS = log2(blockSize)
        let lbads = if ns.BlockSize = 4096 then 12u else 9u
        writeU32 b 128 (lbads <<< 16)
        b

    let buildActiveNsList (startAfterNsid: uint32) =
        let b = Array.zeroCreate<byte> PageSize
        let mutable off = 0
        for i in 1 .. nsCount do
            let id = uint32 i
            if id > startAfterNsid && off + 4 <= PageSize then
                writeU32 b off id
                off <- off + 4
        b

    let buildNsDescList (ns: NvmeNamespace) =
        let b = Array.zeroCreate<byte> PageSize
        // EUI-64 descriptor (NIDT=1, NIDL=8)
        b.[0] <- 1uy; b.[1] <- 8uy
        b.[4] <- 0x52uy; b.[5] <- 0x42uy; b.[6] <- 0x54uy; b.[7] <- 0x01uy
        writeU32 b 8 ns.Nsid
        // NGUID descriptor (NIDT=2, NIDL=16)
        b.[12] <- 2uy; b.[13] <- 16uy
        b.[16] <- 0x52uy; b.[17] <- 0x42uy; b.[18] <- 0x54uy; b.[19] <- 0x00uy
        writeU32 b 28 ns.Nsid
        b

    // ------------------------------------------------------------------------
    // Log page builders
    // ------------------------------------------------------------------------
    let writeU128 (buf: byte[]) (off: int) (lo: uint64) =
        writeU64 buf off lo
        writeU64 buf (off + 8) 0UL

    let buildSmartHealthLog () =
        let b = Array.zeroCreate<byte> 512
        b.[0] <- 0uy                           // Critical Warning
        writeU16 b 1 310us                     // Composite Temperature: 310 K (37 C)
        b.[3] <- 100uy                         // Available Spare %
        b.[4] <- 10uy                          // Available Spare Threshold %
        b.[5] <- 0uy                           // Percentage Used %
        // Data Units Read/Written are reported in units of 1000 * 512 bytes (512,000 B), rounded up
        let duRead = if bytesRead = 0UL then 0UL else (bytesRead + 511999UL) / 512000UL
        let duWrite = if bytesWritten = 0UL then 0UL else (bytesWritten + 511999UL) / 512000UL
        writeU128 b 32 duRead
        writeU128 b 48 duWrite
        writeU128 b 64 hostReadCmds
        writeU128 b 80 hostWriteCmds
        let elapsedMin = uint64 (max 0L (host.ClockNowNs() - startNs)) / 60_000_000_000UL
        writeU128 b 96 0UL                     // Controller Busy Time
        writeU128 b 112 powerCycles
        writeU128 b 128 (elapsedMin / 60UL)    // Power On Hours
        writeU128 b 144 unsafeShutdowns
        writeU128 b 160 mediaErrors
        writeU128 b 176 errLogSeq
        b

    let buildErrorInfoLog () =
        let b = Array.zeroCreate<byte> (16 * 64)
        for i in 0 .. errorLog.Count - 1 do
            let e = errorLog.[errorLog.Count - 1 - i] // newest first
            let off = i * 64
            writeU64 b off e.ErrorCount
            writeU16 b (off + 8) e.SqId
            writeU16 b (off + 10) e.CmdId
            writeU16 b (off + 12) (e.Status <<< 1)
            writeU64 b (off + 16) e.Lba
            writeU32 b (off + 24) e.Nsid
        b

    let buildFwSlotLog () =
        let b = Array.zeroCreate<byte> 512
        b.[0] <- 0x01uy                        // Active firmware info: slot 1
        writeAsciiPadded b 8 8 options.Firmware
        b

    // ------------------------------------------------------------------------
    // Admin command execution
    // ------------------------------------------------------------------------
    let executeAdminCmd (sq: NvmeSq) (cq: NvmeCq) (sqe: byte[]) =
        let opc = sqe.[0]
        let cid = readU16 sqe 2
        let nsid = readU32 sqe 4
        let prp1 = readU64 sqe 24
        let prp2 = readU64 sqe 32
        let cdw10 = readU32 sqe 40
        let cdw11 = readU32 sqe 44
        let cdw12 = readU32 sqe 48
        let cdw13 = readU32 sqe 52

        // Check AdminTimeout fault injection (holds command without posting CQE)
        match tryConsumeFault opc (function AdminTimeout -> true | _ -> false) with
        | Some _ ->
            heldAdmin.Add({ Cid = cid; Opcode = opc; Nsid = nsid })
            log ("fault: injected admin timeout for opc=0x" + opc.ToString("x2") + " cid=" + string cid)
        | None ->
            let mutable st = StatusSuccess
            let mutable dw0 = 0u
            let mutable suppressCqe = false

            match opc with
            | AdminIdentify ->
                let cns = byte (cdw10 &&& 0xFFu)
                let payload =
                    match cns with
                    | CnsController -> Some (buildIdentifyController ())
                    | CnsNamespace ->
                        match namespaces.TryGetValue(nsid) with
                        | true, ns -> Some (buildIdentifyNamespace ns)
                        | _ ->
                            st <- StatusInvalidNamespace
                            None
                    | CnsActiveNsList ->
                        Some (buildActiveNsList nsid)
                    | CnsNsDescList ->
                        match namespaces.TryGetValue(nsid) with
                        | true, ns -> Some (buildNsDescList ns)
                        | _ ->
                            st <- StatusInvalidNamespace
                            None
                    | _ ->
                        st <- StatusInvalidField
                        None
                match payload with
                | Some buf ->
                    match tryConsumeFault opc (function DmaError -> true | _ -> false) with
                    | Some _ -> st <- StatusDataTransferError
                    | None ->
                        if not (prpTransfer prp1 prp2 buf buf.Length false) then
                            st <- StatusDataTransferError
                | None -> ()

            | AdminCreateIoCq ->
                let qid = int (cdw10 &&& 0xFFFFu)
                let qsize = int ((cdw10 >>> 16) &&& 0xFFFFu) + 1
                let pc = (cdw11 &&& 1u) <> 0u
                let ien = (cdw11 &&& 2u) <> 0u
                let iv = int ((cdw11 >>> 16) &&& 0xFFFFu)
                if qid < 1 || qid > maxIoQueues || ioCqs.ContainsKey(qid) then
                    st <- StatusInvalidQueueId
                elif qsize < 2 || qsize > mqes + 1 then
                    st <- StatusInvalidQueueSize
                elif not pc || prp1 = 0UL || (prp1 &&& 0xFFFUL) <> 0UL then
                    st <- StatusInvalidField
                else
                    ioCqs.[qid] <-
                        { Qid = qid
                          DmaAddr = prp1
                          Size = qsize
                          IrqEnabled = ien
                          IrqVector = iv
                          Head = 0
                          Tail = 0
                          Phase = 1 }

            | AdminCreateIoSq ->
                let qid = int (cdw10 &&& 0xFFFFu)
                let qsize = int ((cdw10 >>> 16) &&& 0xFFFFu) + 1
                let pc = (cdw11 &&& 1u) <> 0u
                let cqid = int ((cdw11 >>> 16) &&& 0xFFFFu)
                if qid < 1 || qid > maxIoQueues || ioSqs.ContainsKey(qid) then
                    st <- StatusInvalidQueueId
                elif qsize < 2 || qsize > mqes + 1 then
                    st <- StatusInvalidQueueSize
                elif not (ioCqs.ContainsKey(cqid)) then
                    st <- StatusCompletionQueueInvalid
                elif not pc || prp1 = 0UL || (prp1 &&& 0xFFFUL) <> 0UL then
                    st <- StatusInvalidField
                else
                    ioSqs.[qid] <-
                        { Qid = qid
                          CqId = cqid
                          DmaAddr = prp1
                          Size = qsize
                          Head = 0
                          Tail = 0 }

            | AdminDeleteIoSq ->
                let qid = int (cdw10 &&& 0xFFFFu)
                if qid < 1 || not (ioSqs.Remove(qid)) then
                    st <- StatusInvalidQueueId

            | AdminDeleteIoCq ->
                let qid = int (cdw10 &&& 0xFFFFu)
                if qid < 1 || not (ioCqs.ContainsKey(qid)) then
                    st <- StatusInvalidQueueId
                else
                    let mutable inUse = false
                    for sq in ioSqs.Values do
                        if sq.CqId = qid then inUse <- true
                    if inUse then
                        st <- StatusInvalidQueueDeletion
                    else
                        ioCqs.Remove(qid) |> ignore

            | AdminSetFeatures ->
                let fid = byte (cdw10 &&& 0xFFu)
                match fid with
                | FeatArbitration -> featArbitration <- cdw11
                | FeatPowerMgmt -> featPowerMgmt <- cdw11
                | FeatTempThreshold -> featTempThreshold <- cdw11
                | FeatErrorRecovery -> featErrorRecovery <- cdw11
                | FeatVolatileWriteCache -> featVwc <- cdw11 &&& 1u
                | FeatNumberOfQueues ->
                    let reqSq = int (cdw11 &&& 0xFFFFu)
                    let reqCq = int ((cdw11 >>> 16) &&& 0xFFFFu)
                    let maxAlloc = maxIoQueues - 1
                    let allocSq = min maxAlloc reqSq
                    let allocCq = min maxAlloc reqCq
                    dw0 <- uint32 allocSq ||| (uint32 allocCq <<< 16)
                | FeatIrqCoalescing -> featIrqCoalescing <- cdw11
                | FeatIrqVectorConfig ->
                    let iv = int (cdw11 &&& 0xFFFFu)
                    featIrqVecCfg.[iv] <- cdw11
                | FeatWriteAtomicity -> featWriteAtomicity <- cdw11 &&& 1u
                | FeatAsyncEventConfig -> featAsyncEventCfg <- cdw11
                | _ -> st <- StatusInvalidField

            | AdminGetFeatures ->
                let fid = byte (cdw10 &&& 0xFFu)
                match fid with
                | FeatArbitration -> dw0 <- featArbitration
                | FeatPowerMgmt -> dw0 <- featPowerMgmt
                | FeatTempThreshold -> dw0 <- featTempThreshold
                | FeatErrorRecovery -> dw0 <- featErrorRecovery
                | FeatVolatileWriteCache -> dw0 <- featVwc
                | FeatNumberOfQueues ->
                    let maxAlloc = uint32 (maxIoQueues - 1)
                    dw0 <- maxAlloc ||| (maxAlloc <<< 16)
                | FeatIrqCoalescing -> dw0 <- featIrqCoalescing
                | FeatIrqVectorConfig ->
                    let iv = int (cdw11 &&& 0xFFFFu)
                    match featIrqVecCfg.TryGetValue(iv) with
                    | true, v -> dw0 <- v
                    | _ -> dw0 <- uint32 iv
                | FeatWriteAtomicity -> dw0 <- featWriteAtomicity
                | FeatAsyncEventConfig -> dw0 <- featAsyncEventCfg
                | _ -> st <- StatusInvalidField

            | AdminGetLogPage ->
                let lid = byte (cdw10 &&& 0xFFu)
                let numdl = (cdw10 >>> 16) &&& 0xFFFFu
                let numdu = cdw11 &&& 0xFFFFu
                let reqBytes = int (((uint64 numdu <<< 16) ||| uint64 numdl) + 1UL) * 4
                let lpo = int (uint64 cdw12 ||| (uint64 cdw13 <<< 32))
                let logPage =
                    match lid with
                    | LogErrorInfo -> Some (buildErrorInfoLog ())
                    | LogSmartHealth -> Some (buildSmartHealthLog ())
                    | LogFwSlot -> Some (buildFwSlotLog ())
                    | _ ->
                        st <- StatusInvalidLogPage
                        None
                match logPage with
                | Some full ->
                    let outBuf = Array.zeroCreate<byte> reqBytes
                    if lpo >= 0 && lpo < full.Length then
                        let copyLen = min reqBytes (full.Length - lpo)
                        Buffer.BlockCopy(full, lpo, outBuf, 0, copyLen)
                    match tryConsumeFault opc (function DmaError -> true | _ -> false) with
                    | Some _ -> st <- StatusDataTransferError
                    | None ->
                        if not (prpTransfer prp1 prp2 outBuf reqBytes false) then
                            st <- StatusDataTransferError
                | None -> ()

            | AdminAbort ->
                let targetSq = int (cdw10 &&& 0xFFFFu)
                let targetCid = uint16 ((cdw10 >>> 16) &&& 0xFFFFu)
                let mutable aborted = false
                if targetSq = 0 then
                    let mutable i = 0
                    while not aborted && i < heldAdmin.Count do
                        if heldAdmin.[i].Cid = targetCid then
                            heldAdmin.RemoveAt(i)
                            postCqe cq 0 sq.Head targetCid StatusAbortedHost 0u
                            aborted <- true
                        else
                            i <- i + 1
                    let mutable j = 0
                    while not aborted && j < pendingAers.Count do
                        if pendingAers.[j] = targetCid then
                            pendingAers.RemoveAt(j)
                            postCqe cq 0 sq.Head targetCid StatusAbortedHost 0u
                            aborted <- true
                        else
                            j <- j + 1
                dw0 <- if aborted then 0u else 1u

            | AdminAsyncEventReq ->
                if pendingAsyncEvents.Count > 0 then
                    dw0 <- pendingAsyncEvents.Dequeue()
                elif pendingAers.Count >= maxAers then
                    st <- StatusAsyncEventReqLimitExceeded
                else
                    pendingAers.Add(cid)
                    suppressCqe <- true

            | _ ->
                st <- StatusInvalidOpcode

            if not suppressCqe then
                if st <> StatusSuccess then
                    recordErrorLog 0 cid st 0UL nsid
                postCqe cq 0 sq.Head cid st dw0

    // ------------------------------------------------------------------------
    // I/O command execution
    // ------------------------------------------------------------------------
    let executeIoCmd (sq: NvmeSq) (cq: NvmeCq) (sqe: byte[]) =
        let opc = sqe.[0]
        let cid = readU16 sqe 2
        let nsid = readU32 sqe 4
        let prp1 = readU64 sqe 24
        let prp2 = readU64 sqe 32
        let cdw10 = readU32 sqe 40
        let cdw11 = readU32 sqe 44
        let cdw12 = readU32 sqe 48
        let slba = uint64 cdw10 ||| (uint64 cdw11 <<< 32)
        let nlbCount = uint64 (cdw12 &&& 0xFFFFu) + 1UL

        let mutable st = StatusSuccess
        let mutable errLba = slba

        match namespaces.TryGetValue(nsid) with
        | false, _ ->
            st <- StatusInvalidNamespace
        | true, ns ->
            match opc with
            | IoFlush ->
                ns.Flush()
                flushCount <- flushCount + 1UL

            | IoRead ->
                match tryConsumeFault opc (function InvalidLba | MediaError | DmaError -> true | _ -> false) with
                | Some InvalidLba ->
                    st <- StatusLbaOutOfRange
                | Some MediaError ->
                    mediaErrors <- mediaErrors + 1UL
                    st <- StatusUnrecoveredReadError
                | Some DmaError ->
                    st <- StatusDataTransferError
                | _ ->
                    if slba >= ns.BlockCount || nlbCount > ns.BlockCount - slba then
                        st <- StatusLbaOutOfRange
                    else
                        let xferBytes = int (nlbCount * uint64 ns.BlockSize)
                        let buf = Array.zeroCreate<byte> xferBytes
                        ns.Read(slba, nlbCount, buf)
                        if not (prpTransfer prp1 prp2 buf xferBytes false) then
                            st <- StatusDataTransferError
                        else
                            hostReadCmds <- hostReadCmds + 1UL
                            bytesRead <- bytesRead + uint64 xferBytes

            | IoWrite ->
                match tryConsumeFault opc (function InvalidLba | MediaError | DmaError -> true | _ -> false) with
                | Some InvalidLba ->
                    st <- StatusLbaOutOfRange
                | Some MediaError ->
                    mediaErrors <- mediaErrors + 1UL
                    st <- StatusWriteFault
                | Some DmaError ->
                    st <- StatusDataTransferError
                | _ ->
                    if slba >= ns.BlockCount || nlbCount > ns.BlockCount - slba then
                        st <- StatusLbaOutOfRange
                    else
                        let xferBytes = int (nlbCount * uint64 ns.BlockSize)
                        let buf = Array.zeroCreate<byte> xferBytes
                        if not (prpTransfer prp1 prp2 buf xferBytes true) then
                            st <- StatusDataTransferError
                        else
                            ns.Write(slba, nlbCount, buf)
                            hostWriteCmds <- hostWriteCmds + 1UL
                            bytesWritten <- bytesWritten + uint64 xferBytes

            | IoWriteZeroes ->
                match tryConsumeFault opc (function InvalidLba | MediaError -> true | _ -> false) with
                | Some InvalidLba ->
                    st <- StatusLbaOutOfRange
                | Some MediaError ->
                    mediaErrors <- mediaErrors + 1UL
                    st <- StatusWriteFault
                | _ ->
                    if slba >= ns.BlockCount || nlbCount > ns.BlockCount - slba then
                        st <- StatusLbaOutOfRange
                    else
                        let dealloc = (cdw12 &&& (1u <<< 25)) <> 0u
                        ns.Zero(slba, nlbCount, dealloc)
                        hostWriteCmds <- hostWriteCmds + 1UL
                        bytesWritten <- bytesWritten + (nlbCount * uint64 ns.BlockSize)

            | IoDatasetMgmt ->
                let nr = int (cdw10 &&& 0xFFu) + 1
                let ad = (cdw11 &&& 0x4u) <> 0u
                let descBytes = nr * 16
                let buf = Array.zeroCreate<byte> descBytes
                match tryConsumeFault opc (function DmaError -> true | _ -> false) with
                | Some _ -> st <- StatusDataTransferError
                | None ->
                    if not (prpTransfer prp1 prp2 buf descBytes true) then
                        st <- StatusDataTransferError
                    elif ad then
                        for i in 0 .. nr - 1 do
                            let off = i * 16
                            let lenBlks = uint64 (readU32 buf (off + 4))
                            let rangeLba = readU64 buf (off + 8)
                            if lenBlks > 0UL && rangeLba < ns.BlockCount then
                                let clamped = min lenBlks (ns.BlockCount - rangeLba)
                                ns.Zero(rangeLba, clamped, true)

            | _ ->
                st <- StatusInvalidOpcode

        if st <> StatusSuccess then
            recordErrorLog sq.Qid cid st errLba nsid
        postCqe cq sq.Qid sq.Head cid st 0u

    // Process SQ entries up to newTail
    let processSq (sq: NvmeSq) (newTail: int) =
        if (csts &&& CstsRdy) = 0u || (csts &&& CstsCfs) <> 0u then ()
        elif newTail < 0 || newTail >= sq.Size then ()
        else
            sq.Tail <- newTail
            let cqOpt =
                if sq.Qid = 0 then adminCq
                else
                    match ioCqs.TryGetValue(sq.CqId) with
                    | true, c -> Some c
                    | _ -> None
            match cqOpt with
            | None -> ()
            | Some cq ->
                let sqe = Array.zeroCreate<byte> SqeSize
                let mutable guard = 0
                while sq.Head <> sq.Tail && guard < sq.Size * 2 do
                    guard <- guard + 1
                    let sqeAddr = sq.DmaAddr + uint64 (sq.Head * SqeSize)
                    sq.Head <- (sq.Head + 1) % sq.Size
                    if not (dmaRead sqeAddr sqe 0 SqeSize) then
                        csts <- csts ||| CstsCfs
                        log ("fatal: failed to DMA read SQE from qid=" + string sq.Qid + " addr=0x" + sqeAddr.ToString("x"))
                    else
                        if sq.Qid = 0 then executeAdminCmd sq cq sqe
                        else executeIoCmd sq cq sqe

    // Process CQ head doorbell
    let processCqHead (qid: int) (newHead: int) =
        let cqOpt =
            if qid = 0 then adminCq
            else
                match ioCqs.TryGetValue(qid) with
                | true, c -> Some c
                | _ -> None
        match cqOpt with
        | Some cq when newHead >= 0 && newHead < cq.Size ->
            cq.Head <- newHead
            updateIntx ()
        | _ -> ()

    // ------------------------------------------------------------------------
    // Register read/write dispatch
    // ------------------------------------------------------------------------
    let readReg32 (off: int) : uint32 =
        if off >= int DoorbellBase && off < 0x2000 then
            // Doorbells are write-only; reads return 0
            0u
        elif off >= int MsixTableOff && off < int MsixTableOff + msixTable.Length then
            readU32 msixTable (off - int MsixTableOff)
        elif off >= int MsixPbaOff && off < int MsixPbaOff + msixPba.Length then
            readU32 msixPba (off - int MsixPbaOff)
        else
            match off with
            | RegCap -> uint32 capReg
            | RegCapHi -> uint32 (capReg >>> 32)
            | RegVs -> Version14
            | RegIntms -> intms
            | RegIntmc -> intms
            | RegCc -> cc
            | RegCsts -> csts
            | RegNssr -> 0u
            | RegAqa -> aqa
            | RegAsq -> uint32 asqBase
            | RegAsqHi -> uint32 (asqBase >>> 32)
            | RegAcq -> uint32 acqBase
            | RegAcqHi -> uint32 (acqBase >>> 32)
            | RegCmbloc -> 0u
            | RegCmbsz -> 0u
            | _ -> 0u

    let writeReg32 (off: int) (v: uint32) =
        if off >= int DoorbellBase && off < 0x2000 then
            let stride = 4 <<< dstrd
            let rel = off - int DoorbellBase
            if (rel % stride) = 0 then
                let idx = rel / stride
                let qid = idx / 2
                let isCq = (idx &&& 1) <> 0
                let dbVal = int (v &&& 0xFFFFu)
                if isCq then
                    processCqHead qid dbVal
                else
                    if qid = 0 then
                        match adminSq with
                        | Some sq -> processSq sq dbVal
                        | None -> ()
                    else
                        match ioSqs.TryGetValue(qid) with
                        | true, sq -> processSq sq dbVal
                        | _ -> ()
        elif off >= int MsixTableOff && off < int MsixTableOff + msixTable.Length then
            let rel = off - int MsixTableOff
            writeU32 msixTable rel v
            // If unmasking a vector with PBA pending bit set, fire it immediately
            if (rel % 16) = 12 && (v &&& 1u) = 0u then
                let vec = rel / 16
                let bi = vec >>> 3
                let mask = 1uy <<< (vec &&& 7)
                if (msixPba.[bi] &&& mask) <> 0uy && not (isStandaloneMsixMasked vec) then
                    msixPba.[bi] <- msixPba.[bi] &&& (~~~mask)
                    host.IrqRaise vec
        else
            match off with
            | RegIntms ->
                intms <- intms ||| v
                updateIntx ()
            | RegIntmc ->
                intms <- intms &&& (~~~v)
                updateIntx ()
            | RegCc ->
                let prevEn = (cc &&& CcEn) <> 0u
                let nextEn = (v &&& CcEn) <> 0u
                let prevShn = cc &&& CcShnMask
                let nextShn = v &&& CcShnMask
                cc <- v
                if prevEn && not nextEn then
                    resetRuntime true
                elif not prevEn && nextEn then
                    enableController ()
                elif nextEn && nextShn <> prevShn then
                    if nextShn = CcShnNormal || nextShn = CcShnAbrupt then
                        for ns in namespaces.Values do ns.Flush()
                        flushCount <- flushCount + 1UL
                        csts <- (csts &&& ~~~CstsShstMask) ||| CstsShstComplete
                    elif nextShn = CcShnNone then
                        csts <- csts &&& ~~~CstsShstMask
            | RegAqa ->
                aqa <- v &&& 0x0FFF0FFFu
            | RegAsq ->
                asqBase <- (asqBase &&& 0xFFFFFFFF00000000UL) ||| (uint64 v &&& 0xFFFFF000UL)
            | RegAsqHi ->
                asqBase <- (asqBase &&& 0x00000000FFFFFFFFUL) ||| (uint64 v <<< 32)
            | RegAcq ->
                acqBase <- (acqBase &&& 0xFFFFFFFF00000000UL) ||| (uint64 v &&& 0xFFFFF000UL)
            | RegAcqHi ->
                acqBase <- (acqBase &&& 0x00000000FFFFFFFFUL) ||| (uint64 v <<< 32)
            | _ -> ()

    // ------------------------------------------------------------------------
    // Public API (PCIe + MMIO + Lifecycle + Diagnostics + Fault Injection)
    // ------------------------------------------------------------------------
    member _.VendorId = options.VendorId
    member _.DeviceId = options.DeviceId
    member _.Revision = options.Revision
    member _.ClassCode = ClassCodeNvme
    member _.Subsystem = (options.SubsysVendorId, options.SubsysDeviceId)
    member _.Bar0Size = Bar0Size
    member _.Options = options
    member _.NamespaceCount = nsCount
    member _.BlockSize = blockSize
    member _.NamespaceBlocks = uint64 (nsSizeBytes / uint64 blockSize)
    member _.IsEnabled = (csts &&& CstsRdy) <> 0u
    member _.Csts = csts
    member _.Cc = cc
    member _.FlushCount = flushCount
    member _.ResetCount = resetCount
    member _.MediaErrorCount = mediaErrors
    member _.ErrorLogCount = errLogSeq
    member _.FaultCount = totalFaultsTriggered
    member _.PendingAdminCount = heldAdmin.Count
    member _.PendingAerCount = pendingAers.Count
    member _.PendingAsyncEventCount = pendingAsyncEvents.Count
    member _.ActiveIoSqCount = ioSqs.Count
    member _.ActiveIoCqCount = ioCqs.Count
    member _.IntxAsserted = intxAsserted
    member _.BusMasterEnabled = busMasterEnabled ()
    member _.Bar0Address = pciBar0Base ||| (pciBar1Base <<< 32)
    member _.VolatileWriteCacheEnabled = (featVwc &&& 1u) <> 0u

    member _.ConfigRead(off: int, len: int) : uint32 voption =
        if off < 0 || len < 1 || len > 4 || off + len > cfg.Length then
            ValueNone
        elif options.HostOwnsPciCaps && off < 0x40 then
            // Host owns standard header when running inside QEMU fsc-pci-model
            ValueNone
        elif options.HostOwnsPciCaps &&
             ((off >= PciCapMsiOff && off < PciCapMsiOff + 24) ||
              (off >= PciCapMsixOff && off < PciCapMsixOff + 12)) then
            ValueNone
        else
            let mutable v = 0u
            if off = 0x10 && len = 4 && bar0Sizing then
                v <- uint32 (~~~(Bar0Size - 1UL)) ||| 0x4u // 16 KiB, 64-bit MMIO
            elif off = 0x14 && len = 4 && bar1Sizing then
                v <- 0xFFFFFFFFu
            else
                for i in 0 .. len - 1 do
                    v <- v ||| (uint32 cfg.[off + i] <<< (i * 8))
            ValueSome v

    member _.ConfigWrite(off: int, len: int, value: uint32) =
        if off < 0 || len < 1 || len > 4 || off + len > cfg.Length then ()
        else
            if off = 0x10 && len = 4 then
                if value = 0xFFFFFFFFu then
                    bar0Sizing <- true
                else
                    bar0Sizing <- false
                    pciBar0Base <- uint64 (value &&& uint32 (~~~(Bar0Size - 1UL)))
                    writeU32 cfg 0x10 (uint32 pciBar0Base ||| 0x4u)
            elif off = 0x14 && len = 4 then
                if value = 0xFFFFFFFFu then
                    bar1Sizing <- true
                else
                    bar1Sizing <- false
                    pciBar1Base <- uint64 value
                    writeU32 cfg 0x14 value
            elif (off = 0x04 || off = 0x05) && off + len <= 0x06 then
                let mutable nextCmd = uint32 pciCmd
                for i in 0 .. len - 1 do
                    let sh = ((off - 0x04) + i) * 8
                    nextCmd <- (nextCmd &&& (~~~(0xFFu <<< sh))) ||| (((value >>> (i * 8)) &&& 0xFFu) <<< sh)
                pciCmd <- uint16 (nextCmd &&& 0x0547u) // writable bits: IO, MEM, BME, PAR, SERR, INTx disable
                writeU16 cfg 0x04 pciCmd
                updateIntx ()
            elif off = PciCapMsixOff + 2 && len = 2 then
                let cur = readU16 cfg (PciCapMsixOff + 2)
                let next = (cur &&& 0x3FFFus) ||| (uint16 value &&& 0xC000us)
                writeU16 cfg (PciCapMsixOff + 2) next
                flushPendingMsix ()
                updateIntx ()
            elif off = PciCapMsixOff && len = 4 then
                let cur = readU16 cfg (PciCapMsixOff + 2)
                let next = (cur &&& 0x3FFFus) ||| (uint16 (value >>> 16) &&& 0xC000us)
                writeU16 cfg (PciCapMsixOff + 2) next
                flushPendingMsix ()
                updateIntx ()
            elif off = PciCapMsiOff + 2 && len = 2 then
                let cur = readU16 cfg (PciCapMsiOff + 2)
                let next = (cur &&& 0xFF8Eus) ||| (uint16 value &&& 0x0071us)
                writeU16 cfg (PciCapMsiOff + 2) next
                updateIntx ()
            elif off = PciCapMsiOff && len = 4 then
                let cur = readU16 cfg (PciCapMsiOff + 2)
                let next = (cur &&& 0xFF8Eus) ||| (uint16 (value >>> 16) &&& 0x0071us)
                writeU16 cfg (PciCapMsiOff + 2) next
                updateIntx ()
            elif off >= 0x40 then
                for i in 0 .. len - 1 do
                    cfg.[off + i] <- byte (value >>> (i * 8))

    member _.BarRead(off: uint64, dst: byte[]) =
        let len = dst.Length
        Array.Clear(dst, 0, len)
        if off + uint64 len <= Bar0Size then
            let baseOff = int off
            if len = 8 && (baseOff % 8) = 0 then
                let lo = readReg32 baseOff
                let hi = readReg32 (baseOff + 4)
                writeU32 dst 0 lo
                writeU32 dst 4 hi
            elif len = 4 && (baseOff % 4) = 0 then
                writeU32 dst 0 (readReg32 baseOff)
            else
                for i in 0 .. len - 1 do
                    let a = baseOff + i
                    let r = readReg32 (a &&& ~~~3)
                    dst.[i] <- byte (r >>> ((a &&& 3) * 8))

    member _.BarWrite(off: uint64, src: byte[]) =
        let len = src.Length
        if off + uint64 len <= Bar0Size then
            let baseOff = int off
            if len = 8 && (baseOff % 8) = 0 then
                let lo = readU32 src 0
                let hi = readU32 src 4
                writeReg32 baseOff lo
                writeReg32 (baseOff + 4) hi
            elif len = 4 && (baseOff % 4) = 0 then
                writeReg32 baseOff (readU32 src 0)
            else
                let mutable i = 0
                while i < len do
                    let a = baseOff + i
                    let reg = a &&& ~~~3
                    let mutable cur = readReg32 reg
                    while i < len && ((baseOff + i) &&& ~~~3) = reg do
                        let sh = ((baseOff + i) &&& 3) * 8
                        cur <- (cur &&& (~~~(0xFFu <<< sh))) ||| (uint32 src.[i] <<< sh)
                        i <- i + 1
                    writeReg32 reg cur

    member _.Reset() =
        resetRuntime false
        initConfigSpace ()

    member _.TriggerAsyncEvent(eventType: byte, eventInfo: byte, logPageId: byte) =
        let dw0 = uint32 eventType ||| (uint32 eventInfo <<< 8) ||| (uint32 logPageId <<< 16)
        match adminSq, adminCq with
        | Some sq, Some cq when pendingAers.Count > 0 ->
            let cid = pendingAers.[0]
            pendingAers.RemoveAt(0)
            postCqe cq 0 sq.Head cid StatusSuccess dw0
        | _ ->
            if pendingAsyncEvents.Count < 16 then
                pendingAsyncEvents.Enqueue(dw0)

    member _.InjectFault(kind: NvmeFaultKind, ?opcode: byte, ?count: int) =
        let rem = defaultArg count 1
        faults.Add({ Kind = kind; Opcode = opcode; Remaining = rem })

    member _.ClearFaults() =
        faults.Clear()

    member _.Passed = (csts &&& CstsCfs) = 0u

    member _.Summary() =
        "rdy=" + string ((csts &&& CstsRdy) <> 0u)
        + " csts=0x" + csts.ToString("x")
        + " ioSQ=" + string ioSqs.Count
        + " ioCQ=" + string ioCqs.Count
        + " rdCmd=" + string hostReadCmds
        + " wrCmd=" + string hostWriteCmds
        + " flushes=" + string flushCount
        + " resets=" + string resetCount
        + " mediaErr=" + string mediaErrors
        + " faults=" + string totalFaultsTriggered

    member this.HandleControl(cmd: string) : int =
        let parts =
            (if isNull cmd then "" else cmd.Trim())
                .Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)
        if parts.Length = 0 then -1
        else
            match parts.[0].ToLowerInvariant() with
            | "status" ->
                log ("status: " + this.Summary())
                0
            | "aer" when parts.Length >= 4 ->
                match Byte.TryParse(parts.[1]), Byte.TryParse(parts.[2]), Byte.TryParse(parts.[3]) with
                | (true, et), (true, ei), (true, lid) ->
                    this.TriggerAsyncEvent(et, ei, lid)
                    0
                | _ -> -1
            | "fault" when parts.Length >= 2 ->
                match parts.[1].ToLowerInvariant() with
                | "media" -> this.InjectFault(MediaError); 0
                | "lba" -> this.InjectFault(InvalidLba); 0
                | "admin-timeout" -> this.InjectFault(AdminTimeout); 0
                | "dma" -> this.InjectFault(DmaError); 0
                | "clear" -> this.ClearFaults(); 0
                | _ -> -1
            | _ -> -1
