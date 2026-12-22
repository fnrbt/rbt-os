namespace FakeAhci

open System

/// AHCI 1.3.1 register offsets, bit definitions, FIS layouts, ATA opcodes,
/// and little-endian / ATA byte-swapped encoding helpers.
module AhciRegs =

    // ------------------------------------------------------------------------
    // General Constants
    // ------------------------------------------------------------------------
    let [<Literal>] Version131 = 0x00010301u
    let [<Literal>] MaxPorts = 32
    let [<Literal>] MaxCommandSlots = 32
    let [<Literal>] SectorSize = 512
    let [<Literal>] HbaRegsSize = 0x100
    let [<Literal>] PortRegsBase = 0x100
    let [<Literal>] PortRegsStride = 0x80
    let [<Literal>] CmdHeaderSize = 32
    let [<Literal>] PrdtEntrySize = 16
    let [<Literal>] PrdtOffsetInCmdTable = 0x80
    let [<Literal>] MaxPrdBytes = 0x400000      // 4 MiB per PRD entry (DBC is 22-bit)
    let [<Literal>] FisRxAreaSize = 256
    let [<Literal>] FisOffDmaSetup = 0x00
    let [<Literal>] FisOffPioSetup = 0x20
    let [<Literal>] FisOffD2hReg = 0x40
    let [<Literal>] FisOffSdb = 0x58

    // ------------------------------------------------------------------------
    // HBA Generic Host Control Registers (AHCI 1.3.1 §3.1)
    // ------------------------------------------------------------------------
    let [<Literal>] HbaCap = 0x00               // Host Capabilities (RO)
    let [<Literal>] HbaGhc = 0x04               // Global Host Control (RW)
    let [<Literal>] HbaIs = 0x08                // Interrupt Status (RWC)
    let [<Literal>] HbaPi = 0x0C                // Ports Implemented (RO)
    let [<Literal>] HbaVs = 0x10                // Version (RO)
    let [<Literal>] HbaCccCtl = 0x14            // Command Completion Coalescing Control
    let [<Literal>] HbaCccPorts = 0x18          // Command Completion Coalescing Ports
    let [<Literal>] HbaEmLoc = 0x1C             // Enclosure Management Location
    let [<Literal>] HbaEmCtl = 0x20             // Enclosure Management Control
    let [<Literal>] HbaCap2 = 0x24              // Host Capabilities Extended (RO)
    let [<Literal>] HbaBohc = 0x28              // BIOS/OS Handoff Control and Status

    // CAP bits
    let [<Literal>] CapS64a = 0x80000000u       // Supports 64-bit Addressing
    let [<Literal>] CapSncq = 0x40000000u       // Supports Native Command Queuing
    let [<Literal>] CapSss = 0x08000000u        // Supports Staggered Spin-up
    let [<Literal>] CapSclo = 0x01000000u       // Supports Command List Override
    let [<Literal>] CapIssGen3 = 0x00300000u    // Interface Speed Support: Gen 3 (6 Gbps)
    let [<Literal>] CapSam = 0x00040000u        // Supports AHCI Mode Only
    let [<Literal>] CapPmd = 0x00008000u        // PIO Multiple DRQ Block
    let [<Literal>] CapSsc = 0x00004000u        // Slumber State Capable
    let [<Literal>] CapPsc = 0x00002000u        // Partial State Capable

    let inline buildCap (portCount: int) (slotCount: int) (s64a: bool) =
        let np = uint32 ((max 1 (min MaxPorts portCount)) - 1) &&& 0x1Fu
        let ncs = (uint32 ((max 1 (min MaxCommandSlots slotCount)) - 1) &&& 0x1Fu) <<< 8
        let s64 = if s64a then CapS64a else 0u
        np ||| ncs ||| CapPsc ||| CapSsc ||| CapPmd ||| CapSam ||| CapIssGen3 ||| CapSclo ||| CapSss ||| CapSncq ||| s64

    // GHC bits
    let [<Literal>] GhcHr = 0x00000001u         // HBA Reset (W1S, self-clearing)
    let [<Literal>] GhcIe = 0x00000002u         // Interrupt Enable (RW)
    let [<Literal>] GhcMrsm = 0x00000004u       // MSI Revert to Single Message (RO)
    let [<Literal>] GhcAe = 0x80000000u         // AHCI Enable (RO=1 when CAP.SAM=1)

    // CAP2 bits
    let [<Literal>] Cap2Boh = 0x00000001u       // BIOS/OS Handoff Supported

    // BOHC bits
    let [<Literal>] BohcBos = 0x00000001u       // BIOS Owned Semaphore
    let [<Literal>] BohcOos = 0x00000002u       // OS Owned Semaphore
    let [<Literal>] BohcSooe = 0x00000004u      // SMI on OS Ownership Change Enable
    let [<Literal>] BohcOoc = 0x00000008u       // OS Ownership Change
    let [<Literal>] BohcBb = 0x00000010u        // BIOS Busy

    // ------------------------------------------------------------------------
    // Port Registers (AHCI 1.3.1 §3.3, relative to 0x100 + port * 0x80)
    // ------------------------------------------------------------------------
    let [<Literal>] PxClb = 0x00                // Command List Base Address (1024B aligned)
    let [<Literal>] PxClbu = 0x04               // Command List Base Address Upper 32-bits
    let [<Literal>] PxFb = 0x08                 // FIS Base Address (256B aligned)
    let [<Literal>] PxFbu = 0x0C                // FIS Base Address Upper 32-bits
    let [<Literal>] PxIs = 0x10                 // Interrupt Status (RWC)
    let [<Literal>] PxIe = 0x14                 // Interrupt Enable (RW)
    let [<Literal>] PxCmd = 0x18                // Command and Status (RW)
    let [<Literal>] PxTfd = 0x20                // Task File Data (RO)
    let [<Literal>] PxSig = 0x24                // Signature (RO)
    let [<Literal>] PxSsts = 0x28               // Serial ATA Status (RO)
    let [<Literal>] PxSctl = 0x2C               // Serial ATA Control (RW)
    let [<Literal>] PxSerr = 0x30               // Serial ATA Error (RWC)
    let [<Literal>] PxSact = 0x34               // Serial ATA Active (RW1S)
    let [<Literal>] PxCi = 0x38                 // Command Issue (RW1S)
    let [<Literal>] PxSntf = 0x3C               // Serial ATA Notification (RWC)
    let [<Literal>] PxFbs = 0x40                // FIS-based Switching Control
    let [<Literal>] PxDevSlp = 0x44             // Device Sleep

    // PxIS / PxIE bits
    let [<Literal>] PxIsDhrs = 0x00000001u      // Device to Host Register FIS
    let [<Literal>] PxIsPss = 0x00000002u       // PIO Setup FIS
    let [<Literal>] PxIsDss = 0x00000004u       // DMA Setup FIS
    let [<Literal>] PxIsSdbs = 0x00000008u      // Set Device Bits FIS
    let [<Literal>] PxIsUfs = 0x00000010u       // Unknown FIS (RO)
    let [<Literal>] PxIsDps = 0x00000020u       // Descriptor Processed
    let [<Literal>] PxIsPcs = 0x00000040u       // Port Connect Change Status
    let [<Literal>] PxIsPrcs = 0x00400000u      // PhyRdy Change Status
    let [<Literal>] PxIsOfs = 0x04000000u       // Overflow Status
    let [<Literal>] PxIsInfs = 0x08000000u      // Interface Non-fatal Error Status
    let [<Literal>] PxIsIfs = 0x10000000u       // Interface Fatal Error Status
    let [<Literal>] PxIsHbds = 0x20000000u      // Host Bus Data Error Status
    let [<Literal>] PxIsHbfs = 0x40000000u      // Host Bus Fatal Error Status
    let [<Literal>] PxIsTfes = 0x80000000u      // Task File Error Status

    // PxCMD bits
    let [<Literal>] PxCmdSt = 0x00000001u       // Start
    let [<Literal>] PxCmdSud = 0x00000002u      // Spin-Up Device
    let [<Literal>] PxCmdPod = 0x00000004u      // Power On Device
    let [<Literal>] PxCmdClo = 0x00000008u      // Command List Override (self-clearing)
    let [<Literal>] PxCmdFre = 0x00000010u      // FIS Receive Enable
    let [<Literal>] PxCmdFr = 0x00004000u       // FIS Receive Running (RO)
    let [<Literal>] PxCmdCr = 0x00008000u       // Command List Running (RO)
    let [<Literal>] PxCmdIccMask = 0xF0000000u

    // PxSIG values
    let [<Literal>] SigSata = 0x00000101u       // SATA disk
    let [<Literal>] SigNone = 0xFFFFFFFFu       // No device present

    // PxSSTS values
    let [<Literal>] SstsDetMask = 0x0000000Fu
    let [<Literal>] SstsDetNone = 0x00000000u
    let [<Literal>] SstsDetPresent = 0x00000003u // Device present and Phy established
    let [<Literal>] SstsSpdGen3 = 0x00000030u    // Gen 3 (6 Gbps)
    let [<Literal>] SstsIpmActive = 0x00000100u  // Interface active
    let [<Literal>] SstsActiveGen3 = 0x00000133u // DET=3, SPD=3, IPM=1

    // PxSCTL values
    let [<Literal>] SctlDetMask = 0x0000000Fu
    let [<Literal>] SctlDetReset = 0x00000001u   // Perform COMRESET

    // PxSERR bits
    let [<Literal>] SerrDiagX = 0x04000000u      // Exchanged (COMRESET / link change)

    // ATA Status / Error bits (inside PxTFD)
    let [<Literal>] AtaStErr = 0x01uy
    let [<Literal>] AtaStDrq = 0x08uy
    let [<Literal>] AtaStDsc = 0x10uy
    let [<Literal>] AtaStDf = 0x20uy
    let [<Literal>] AtaStDrdy = 0x40uy
    let [<Literal>] AtaStBsy = 0x80uy

    let [<Literal>] AtaStReady = 0x50uy          // DRDY | DSC
    let [<Literal>] AtaStError = 0x51uy          // DRDY | DSC | ERR
    let [<Literal>] AtaStPioIn = 0x58uy          // DRDY | DSC | DRQ

    let [<Literal>] AtaErrAbrt = 0x04uy          // Aborted command
    let [<Literal>] AtaErrIdnf = 0x10uy          // ID not found (LBA out of range)
    let [<Literal>] AtaErrUnc = 0x40uy           // Uncorrectable data error

    let [<Literal>] TfdAbsent = 0x0000007Fu
    let inline packTfd (err: byte) (sts: byte) : uint32 =
        (uint32 err <<< 8) ||| uint32 sts

    // ------------------------------------------------------------------------
    // FIS Types (SATA 3.x)
    // ------------------------------------------------------------------------
    let [<Literal>] FisTypeH2d = 0x27uy          // Register FIS - Host to Device
    let [<Literal>] FisTypeD2h = 0x34uy          // Register FIS - Device to Host
    let [<Literal>] FisTypeDmaSetup = 0x41uy     // DMA Setup FIS
    let [<Literal>] FisTypePioSetup = 0x5Fuy     // PIO Setup FIS
    let [<Literal>] FisTypeSdb = 0xA1uy          // Set Device Bits FIS

    // ------------------------------------------------------------------------
    // ATA Command Opcodes
    // ------------------------------------------------------------------------
    let [<Literal>] AtaCmdReadNativeMaxExt = 0x27uy
    let [<Literal>] AtaCmdReadDmaExt = 0x25uy
    let [<Literal>] AtaCmdWriteDmaExt = 0x35uy
    let [<Literal>] AtaCmdReadFpdmaQueued = 0x60uy
    let [<Literal>] AtaCmdWriteFpdmaQueued = 0x61uy
    let [<Literal>] AtaCmdReadDma = 0xC8uy
    let [<Literal>] AtaCmdWriteDma = 0xCAuy
    let [<Literal>] AtaCmdStandbyImmediate = 0xE0uy
    let [<Literal>] AtaCmdIdleImmediate = 0xE1uy
    let [<Literal>] AtaCmdCheckPowerMode = 0xE5uy
    let [<Literal>] AtaCmdSleep = 0xE6uy
    let [<Literal>] AtaCmdFlushCache = 0xE7uy
    let [<Literal>] AtaCmdFlushCacheExt = 0xEAuy
    let [<Literal>] AtaCmdIdentifyDevice = 0xECuy
    let [<Literal>] AtaCmdSetFeatures = 0xEFuy
    let [<Literal>] AtaCmdReadNativeMax = 0xF8uy

    // ------------------------------------------------------------------------
    // Command Header DW0 bits
    // ------------------------------------------------------------------------
    let [<Literal>] CmdHdrCflMask = 0x0000001Fu
    let [<Literal>] CmdHdrWrite = 0x00000040u
    let [<Literal>] CmdHdrClearBusy = 0x00000400u

    // ------------------------------------------------------------------------
    // PRDT DW3 bits
    // ------------------------------------------------------------------------
    let [<Literal>] PrdDbcMask = 0x003FFFFFu
    let [<Literal>] PrdInterrupt = 0x80000000u

    // ------------------------------------------------------------------------
    // Little-endian & ATA string helpers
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

    /// Write an ASCII string in ATA IDENTIFY word-swapped byte order, space-padded.
    let writeAtaString (buf: byte[]) (off: int) (byteLen: int) (text: string) =
        let src = if isNull text then "" else text
        for i in 0 .. byteLen - 1 do
            let ch =
                if i < src.Length then
                    let c = int src.[i]
                    if c >= 0x20 && c <= 0x7E then byte c else byte '?'
                else
                    0x20uy
            buf.[off + (i ^^^ 1)] <- ch
