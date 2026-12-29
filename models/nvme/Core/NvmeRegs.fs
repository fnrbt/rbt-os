namespace FakeNvme

open System

/// NVMe 1.4 register offsets, PCIe configuration constants, opcodes, and status codes.
/// Shared by both the controller model and tests to avoid duplicated magic numbers.
module NvmeRegs =

    // ------------------------------------------------------------------------
    // PCIe Identity & BAR layout
    // ------------------------------------------------------------------------
    let [<Literal>] DefaultVendorId = 0x1B36us      // Red Hat / QEMU PCIe vendor ID (standard virtual NVMe)
    let [<Literal>] DefaultDeviceId = 0x0010us      // NVMe Express Controller
    let [<Literal>] DefaultRevision = 0x02uy
    let [<Literal>] DefaultSubsysVendorId = 0x1AF4us
    let [<Literal>] DefaultSubsysDeviceId = 0x1100us
    let [<Literal>] ClassCodeNvme = 0x010802u       // Mass Storage / NVM / NVMe

    let [<Literal>] Bar0Size = 0x4000UL             // 16 KiB 64-bit MMIO BAR0
    let [<Literal>] DoorbellBase = 0x1000UL         // Doorbell region start (0x1000..0x1FFF)
    let [<Literal>] MsixTableBar = 0uy
    let [<Literal>] MsixTableOff = 0x2000u          // MSI-X table inside BAR0 (16 * 16 = 256 B)
    let [<Literal>] MsixPbaBar = 0uy
    let [<Literal>] MsixPbaOff = 0x3000u            // MSI-X PBA inside BAR0 (8 B)
    let [<Literal>] MsixVectors = 16us
    let [<Literal>] MsiVectors = 16uy

    // PCIe config space capability offsets (non-overlapping for fsc_pci_model.h host overlay)
    // Chain: 0x34 -> MSI-X (0x70) -> MSI (0x50) -> PM (0x40) -> PCIe (0x80) -> 0x00
    let [<Literal>] PciCapPmOff = 0x40
    let [<Literal>] PciCapMsiOff = 0x50
    let [<Literal>] PciCapMsixOff = 0x70
    let [<Literal>] PciCapExpOff = 0x80
    let [<Literal>] PcieExtCapDsnOff = 0x100        // Device Serial Number extended capability

    let [<Literal>] PciCommandIo = 0x0001us
    let [<Literal>] PciCommandMem = 0x0002us
    let [<Literal>] PciCommandBusMaster = 0x0004us
    let [<Literal>] PciCommandIntxDisable = 0x0400us

    // ------------------------------------------------------------------------
    // NVMe 1.4 Controller Registers (BAR0)
    // ------------------------------------------------------------------------
    let [<Literal>] RegCap = 0x00                   // 64-bit Capabilities
    let [<Literal>] RegCapHi = 0x04
    let [<Literal>] RegVs = 0x08                    // 32-bit Version
    let [<Literal>] RegIntms = 0x0C                 // 32-bit Interrupt Mask Set
    let [<Literal>] RegIntmc = 0x10                 // 32-bit Interrupt Mask Clear
    let [<Literal>] RegCc = 0x14                    // 32-bit Controller Configuration
    let [<Literal>] RegCsts = 0x1C                  // 32-bit Controller Status
    let [<Literal>] RegNssr = 0x20                  // 32-bit NVM Subsystem Reset (optional)
    let [<Literal>] RegAqa = 0x24                   // 32-bit Admin Queue Attributes
    let [<Literal>] RegAsq = 0x28                   // 64-bit Admin SQ Base Address
    let [<Literal>] RegAsqHi = 0x2C
    let [<Literal>] RegAcq = 0x30                   // 64-bit Admin CQ Base Address
    let [<Literal>] RegAcqHi = 0x34
    let [<Literal>] RegCmbloc = 0x38                // 32-bit CMB Location (0)
    let [<Literal>] RegCmbsz = 0x3C                 // 32-bit CMB Size (0)

    let [<Literal>] Version14 = 0x00010400u         // NVMe 1.4.0

    // CAP fields
    let [<Literal>] DefaultMqes = 63                // 0-based -> 64 entries per queue (matches drivers/storage/nvme.fs)
    let [<Literal>] DefaultDstrd = 0                // stride = 4 <<< 0 = 4 bytes
    let [<Literal>] DefaultTimeoutUnits = 10        // 10 * 500 ms = 5 s
    let [<Literal>] DefaultMaxIoQueues = 16         // max I/O SQs and max I/O CQs

    let inline buildCap (mqes: int) (dstrd: int) (timeoutUnits: int) =
        let cqr = 1UL <<< 16                        // Contiguous Queues Required
        let ams = 0UL <<< 17                        // Round Robin only
        let toVal = (uint64 (timeoutUnits &&& 0xFF)) <<< 24
        let dstrdVal = (uint64 (dstrd &&& 0xF)) <<< 32
        let nssrs = 0UL <<< 36
        let css = 1UL <<< 37                        // NVM Command Set
        let mpsMin = 0UL <<< 48                     // 4 KiB
        let mpsMax = 4UL <<< 52                     // 64 KiB
        uint64 (mqes &&& 0xFFFF) ||| cqr ||| ams ||| toVal ||| dstrdVal ||| nssrs ||| css ||| mpsMin ||| mpsMax

    // CC bits
    let [<Literal>] CcEn = 0x00000001u
    let [<Literal>] CcCssMask = 0x00000070u
    let [<Literal>] CcMpsMask = 0x00000780u
    let [<Literal>] CcAmsMask = 0x00003800u
    let [<Literal>] CcShnMask = 0x0000C000u
    let [<Literal>] CcShnNone = 0x00000000u
    let [<Literal>] CcShnNormal = 0x00004000u
    let [<Literal>] CcShnAbrupt = 0x00008000u
    let [<Literal>] CcIosqesMask = 0x000F0000u
    let [<Literal>] CcIocqesMask = 0x00F00000u

    // CSTS bits
    let [<Literal>] CstsRdy = 0x00000001u
    let [<Literal>] CstsCfs = 0x00000002u
    let [<Literal>] CstsShstMask = 0x0000000Cu
    let [<Literal>] CstsShstNormal = 0x00000000u
    let [<Literal>] CstsShstOccurring = 0x00000004u
    let [<Literal>] CstsShstComplete = 0x00000008u

    // Doorbell offset helpers
    let inline sqDoorbellOff (qid: int) (dstrd: int) =
        int DoorbellBase + (2 * qid) * (4 <<< dstrd)

    let inline cqDoorbellOff (qid: int) (dstrd: int) =
        int DoorbellBase + (2 * qid + 1) * (4 <<< dstrd)

    // ------------------------------------------------------------------------
    // Queue Entry Geometry
    // ------------------------------------------------------------------------
    let [<Literal>] SqeSize = 64
    let [<Literal>] CqeSize = 16
    let [<Literal>] PageSize = 4096

    // ------------------------------------------------------------------------
    // Admin Opcodes
    // ------------------------------------------------------------------------
    let [<Literal>] AdminDeleteIoSq = 0x00uy
    let [<Literal>] AdminCreateIoSq = 0x01uy
    let [<Literal>] AdminGetLogPage = 0x02uy
    let [<Literal>] AdminDeleteIoCq = 0x04uy
    let [<Literal>] AdminCreateIoCq = 0x05uy
    let [<Literal>] AdminIdentify = 0x06uy
    let [<Literal>] AdminAbort = 0x08uy
    let [<Literal>] AdminSetFeatures = 0x09uy
    let [<Literal>] AdminGetFeatures = 0x0Auy
    let [<Literal>] AdminAsyncEventReq = 0x0Cuy

    // Identify CNS values
    let [<Literal>] CnsNamespace = 0x00uy
    let [<Literal>] CnsController = 0x01uy
    let [<Literal>] CnsActiveNsList = 0x02uy
    let [<Literal>] CnsNsDescList = 0x03uy

    // Log Page IDs
    let [<Literal>] LogErrorInfo = 0x01uy
    let [<Literal>] LogSmartHealth = 0x02uy
    let [<Literal>] LogFwSlot = 0x03uy

    // Feature IDs
    let [<Literal>] FeatArbitration = 0x01uy
    let [<Literal>] FeatPowerMgmt = 0x02uy
    let [<Literal>] FeatTempThreshold = 0x04uy
    let [<Literal>] FeatErrorRecovery = 0x05uy
    let [<Literal>] FeatVolatileWriteCache = 0x06uy
    let [<Literal>] FeatNumberOfQueues = 0x07uy
    let [<Literal>] FeatIrqCoalescing = 0x08uy
    let [<Literal>] FeatIrqVectorConfig = 0x09uy
    let [<Literal>] FeatWriteAtomicity = 0x0Auy
    let [<Literal>] FeatAsyncEventConfig = 0x0Buy

    // ------------------------------------------------------------------------
    // NVM I/O Opcodes
    // ------------------------------------------------------------------------
    let [<Literal>] IoFlush = 0x00uy
    let [<Literal>] IoWrite = 0x01uy
    let [<Literal>] IoRead = 0x02uy
    let [<Literal>] IoWriteZeroes = 0x08uy
    let [<Literal>] IoDatasetMgmt = 0x09uy

    // ------------------------------------------------------------------------
    // Status Codes: packed as (SCT <<< 8) ||| SC (goes in CQE DW3 bits 31:17)
    // ------------------------------------------------------------------------
    let [<Literal>] SctGeneric = 0
    let [<Literal>] SctCommandSpecific = 1
    let [<Literal>] SctMediaError = 2

    let inline packStatus (sct: int) (sc: int) =
        ((sct &&& 0x7) <<< 8) ||| (sc &&& 0xFF)

    // Generic Command Status (SCT = 0)
    let [<Literal>] StatusSuccess = 0x0000
    let [<Literal>] StatusInvalidOpcode = 0x0001
    let [<Literal>] StatusInvalidField = 0x0002
    let [<Literal>] StatusDataTransferError = 0x0004
    let [<Literal>] StatusAbortedHost = 0x0007
    let [<Literal>] StatusAbortedSqDelete = 0x0008
    let [<Literal>] StatusInvalidNamespace = 0x000B
    let [<Literal>] StatusLbaOutOfRange = 0x0080

    // Command Specific Status (SCT = 1)
    let [<Literal>] StatusCompletionQueueInvalid = 0x0100
    let [<Literal>] StatusInvalidQueueId = 0x0101
    let [<Literal>] StatusInvalidQueueSize = 0x0102
    let [<Literal>] StatusAbortLimitExceeded = 0x0103
    let [<Literal>] StatusAsyncEventReqLimitExceeded = 0x0105
    let [<Literal>] StatusInvalidLogPage = 0x0109
    let [<Literal>] StatusInvalidQueueDeletion = 0x010C
    let [<Literal>] StatusPrpOffsetInvalid = 0x0013

    // Media and Data Integrity Errors (SCT = 2)
    let [<Literal>] StatusWriteFault = 0x0280
    let [<Literal>] StatusUnrecoveredReadError = 0x0281

    // IRQ modes (matches fsc_pci_model.h FSC_IRQ_*)
    let [<Literal>] IrqModeIntx = 0
    let [<Literal>] IrqModeMsi = 1
    let [<Literal>] IrqModeMsix = 2
    let [<Literal>] IrqModeNone = 3

    // ------------------------------------------------------------------------
    // Little-endian buffer helpers
    // ------------------------------------------------------------------------
    let inline readU16 (buf: byte[]) (off: int) : uint16 =
        uint16 buf.[off] ||| (uint16 buf.[off + 1] <<< 8)

    let inline readU32 (buf: byte[]) (off: int) : uint32 =
        uint32 buf.[off]
        ||| (uint32 buf.[off + 1] <<< 8)
        ||| (uint32 buf.[off + 2] <<< 16)
        ||| (uint32 buf.[off + 3] <<< 24)

    let inline readU64 (buf: byte[]) (off: int) : uint64 =
        uint64 (readU32 buf off) ||| (uint64 (readU32 buf (off + 4)) <<< 32)

    let inline writeU16 (buf: byte[]) (off: int) (v: uint16) =
        buf.[off] <- byte v
        buf.[off + 1] <- byte (v >>> 8)

    let inline writeU32 (buf: byte[]) (off: int) (v: uint32) =
        buf.[off] <- byte v
        buf.[off + 1] <- byte (v >>> 8)
        buf.[off + 2] <- byte (v >>> 16)
        buf.[off + 3] <- byte (v >>> 24)

    let inline writeU64 (buf: byte[]) (off: int) (v: uint64) =
        writeU32 buf off (uint32 v)
        writeU32 buf (off + 4) (uint32 (v >>> 32))

    let writeAsciiPadded (buf: byte[]) (off: int) (len: int) (text: string) =
        let src = if isNull text then "" else text
        for i in 0 .. len - 1 do
            let b =
                if i < src.Length then
                    let c = int src.[i]
                    if c >= 0x20 && c <= 0x7E then byte c else byte '?'
                else
                    0x20uy
            buf.[off + i] <- b
