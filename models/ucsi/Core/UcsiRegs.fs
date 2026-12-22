/// UCSI 1.2 / 2.0 (USB Type-C Connector System Software Interface) register map,
/// command opcodes, status/notification bitfields, USB PD PDO encoders, and
/// VESA DisplayPort Alt-Mode (SVID 0xFF01) VDO helpers matching Linux
/// drivers/usb/typec/ucsi/ucsi.h and displayport.c.
module FakeUcsi.UcsiRegs

// ---------------------------------------------------------------------------
// OPM/PPM Mailbox Layout (UCSI 1.2 Section 4.2, Table 4-1).  UCSI 2.0 grew both
// messages to 256 bytes, which moves MESSAGE_OUT (Linux: UCSIv2_MESSAGE_OUT).
// ---------------------------------------------------------------------------

[<Literal>]
let MailboxSize = 48

[<Literal>]
let OffVersion = 0x00          // 2 bytes (uint16 LE)
[<Literal>]
let OffReserved = 0x02         // 2 bytes
[<Literal>]
let OffCci = 0x04              // 4 bytes (uint32 LE)
[<Literal>]
let OffControl = 0x08          // 8 bytes (uint64 LE)
[<Literal>]
let OffMessageIn = 0x10        // 16 bytes (PPM -> OPM)
[<Literal>]
let OffMessageOut = 0x20       // 16 bytes (OPM -> PPM)
[<Literal>]
let MessageLen = 16
[<Literal>]
let OffMessageOutV2 = 0x110    // 256 bytes (OPM -> PPM)
[<Literal>]
let MessageLenV2 = 256
[<Literal>]
let MailboxSizeV2 = 528

[<Literal>]
let Version12 = 0x0120us       // UCSI 1.2
[<Literal>]
let Version20 = 0x0200us       // UCSI 2.0

// ---------------------------------------------------------------------------
// CCI (Command Status and Connector Change Indication) — 32-bit at 0x04
// ---------------------------------------------------------------------------

[<Literal>]
let CciConnectorMask = 0x0000_00FEu
[<Literal>]
let CciConnectorShift = 1

[<Literal>]
let CciDataLengthMask = 0x0000_FF00u
[<Literal>]
let CciDataLengthShift = 8

[<Literal>]
let CciNotSupported = 0x0200_0000u     // Bit 25
[<Literal>]
let CciCancelComplete = 0x0400_0000u   // Bit 26
[<Literal>]
let CciResetComplete = 0x0800_0000u    // Bit 27
[<Literal>]
let CciBusy = 0x1000_0000u             // Bit 28
[<Literal>]
let CciAckCommand = 0x2000_0000u       // Bit 29
[<Literal>]
let CciError = 0x4000_0000u            // Bit 30
[<Literal>]
let CciCommandComplete = 0x8000_0000u  // Bit 31

let inline makeCci (connector: int) (dataLen: int) (flags: uint32) : uint32 =
    let con = (uint32 (connector &&& 0x7F)) <<< CciConnectorShift
    let len = (uint32 (dataLen &&& 0xFF)) <<< CciDataLengthShift
    con ||| len ||| flags

let inline cciConnector (cci: uint32) : int =
    int ((cci &&& CciConnectorMask) >>> CciConnectorShift)

let inline cciDataLength (cci: uint32) : int =
    int ((cci &&& CciDataLengthMask) >>> CciDataLengthShift)

// ---------------------------------------------------------------------------
// CONTROL Header (64-bit at 0x08) and Command Opcodes
// ---------------------------------------------------------------------------

let inline controlCommand (ctrl: uint64) : byte = byte (ctrl &&& 0xFFUL)
let inline controlDataLength (ctrl: uint64) : int = int ((ctrl >>> 8) &&& 0xFFUL)

[<Literal>]
let CmdPpmReset = 0x01uy
[<Literal>]
let CmdCancel = 0x02uy
[<Literal>]
let CmdConnectorReset = 0x03uy
[<Literal>]
let CmdAckCcCi = 0x04uy
[<Literal>]
let CmdSetNotificationEnable = 0x05uy
[<Literal>]
let CmdGetCapability = 0x06uy
[<Literal>]
let CmdGetConnectorCapability = 0x07uy
[<Literal>]
let CmdSetUom = 0x08uy
[<Literal>]
let CmdSetUor = 0x09uy
[<Literal>]
let CmdSetPdm = 0x0Auy
[<Literal>]
let CmdSetPdr = 0x0Buy
[<Literal>]
let CmdGetAlternateModes = 0x0Cuy
[<Literal>]
let CmdGetCamSupported = 0x0Duy
[<Literal>]
let CmdGetCurrentCam = 0x0Euy
[<Literal>]
let CmdSetNewCam = 0x0Fuy
[<Literal>]
let CmdGetPdos = 0x10uy
[<Literal>]
let CmdGetCableProperty = 0x11uy
[<Literal>]
let CmdGetConnectorStatus = 0x12uy
[<Literal>]
let CmdGetErrorStatus = 0x13uy

// ACK_CC_CI arguments (CONTROL[17:16])
[<Literal>]
let AckConnectorChange = 0x0001_0000UL
[<Literal>]
let AckCommandComplete = 0x0002_0000UL

// CONNECTOR_RESET CONTROL bit 23.  UCSI 1.0: 1 = hard reset.  Removed in 1.1
// (every reset is a hard reset).  Since 2.0: 0 = hard reset, 1 = data reset.
[<Literal>]
let ConnectorResetData = 0x0080_0000UL

// ---------------------------------------------------------------------------
// Notification Enable Bits (CONTROL[31:16] of SET_NOTIFICATION_ENABLE)
// Bits 1..14 align 1:1 with ConnectorStatusChange in GET_CONNECTOR_STATUS.
// ---------------------------------------------------------------------------

[<Literal>]
let NtfyCmdComplete = 0x0001us
[<Literal>]
let NtfyExtSupplyChange = 0x0002us
[<Literal>]
let NtfyPwrOpmodeChange = 0x0004us
[<Literal>]
let NtfyAttention = 0x0008us              // UCSI 2.0
[<Literal>]
let NtfySupportedProviderCaps = 0x0020us
[<Literal>]
let NtfyPwrLevelChange = 0x0040us
[<Literal>]
let NtfyPdResetComplete = 0x0080us
[<Literal>]
let NtfyCamChange = 0x0100us
[<Literal>]
let NtfyBatteryChargingChange = 0x0200us
[<Literal>]
let NtfyPartnerChange = 0x0800us
[<Literal>]
let NtfyPowerDirChange = 0x1000us
[<Literal>]
let NtfySinkPathStatusChange = 0x2000us   // UCSI 2.0
[<Literal>]
let NtfyConnectChange = 0x4000us
[<Literal>]
let NtfyError = 0x8000us

// ---------------------------------------------------------------------------
// GET_CAPABILITY bits
// ---------------------------------------------------------------------------

[<Literal>]
let CapAttrDisabledState = 0x0000_0001u
[<Literal>]
let CapAttrBatteryCharging = 0x0000_0002u
[<Literal>]
let CapAttrUsbPd = 0x0000_0004u
[<Literal>]
let CapAttrTypeCCurrent = 0x0000_0040u
[<Literal>]
let CapAttrPwrSrcAc = 0x0000_0100u
[<Literal>]
let CapAttrPwrSrcOther = 0x0000_0400u
[<Literal>]
let CapAttrPwrSrcVbus = 0x0000_4000u

[<Literal>]
let CapFeatSetUom = 0x0000_0001u
[<Literal>]
let CapFeatSetPdm = 0x0000_0002u
[<Literal>]
let CapFeatAltModeDetails = 0x0000_0004u
[<Literal>]
let CapFeatAltModeOverride = 0x0000_0008u
[<Literal>]
let CapFeatPdoDetails = 0x0000_0010u
[<Literal>]
let CapFeatCableDetails = 0x0000_0020u
[<Literal>]
let CapFeatExtSupplyNtfy = 0x0000_0040u
[<Literal>]
let CapFeatPdResetNtfy = 0x0000_0080u

// ---------------------------------------------------------------------------
// GET_CONNECTOR_CAPABILITY bits
// ---------------------------------------------------------------------------

[<Literal>]
let ConCapOpRpOnly = 0x01uy
[<Literal>]
let ConCapOpRdOnly = 0x02uy
[<Literal>]
let ConCapOpDrp = 0x04uy
[<Literal>]
let ConCapOpAnalogAudio = 0x08uy
[<Literal>]
let ConCapOpDebugAcc = 0x10uy
[<Literal>]
let ConCapOpUsb2 = 0x20uy
[<Literal>]
let ConCapOpUsb3 = 0x40uy
[<Literal>]
let ConCapOpAltMode = 0x80uy

[<Literal>]
let ConCapFlagProvider = 0x01uy
[<Literal>]
let ConCapFlagConsumer = 0x02uy
[<Literal>]
let ConCapFlagSwapToDfp = 0x04uy      // UCSI 1.1
[<Literal>]
let ConCapFlagSwapToUfp = 0x08uy      // UCSI 1.1
[<Literal>]
let ConCapFlagSwapToSrc = 0x10uy      // UCSI 1.1
[<Literal>]
let ConCapFlagSwapToSnk = 0x20uy      // UCSI 1.1

// ---------------------------------------------------------------------------
// SET_UOM / SET_UOR / SET_PDM / SET_PDR role bits (CONTROL[25:23])
// ---------------------------------------------------------------------------

[<Literal>]
let UorDfp = 0x01uy
[<Literal>]
let UorUfp = 0x02uy
[<Literal>]
let UorAcceptDrSwap = 0x04uy

[<Literal>]
let PdrProvider = 0x01uy              // Source
[<Literal>]
let PdrConsumer = 0x02uy              // Sink
[<Literal>]
let PdrAcceptPrSwap = 0x04uy

// ---------------------------------------------------------------------------
// GET_ALTERNATE_MODES recipients
// ---------------------------------------------------------------------------

[<Literal>]
let AltModeRecipientConnector = 0uy
[<Literal>]
let AltModeRecipientSop = 1uy
[<Literal>]
let AltModeRecipientSopPrime = 2uy
[<Literal>]
let AltModeRecipientSopDoublePrime = 3uy

// ---------------------------------------------------------------------------
// GET_CONNECTOR_STATUS flags (bytes 2..3)
// ---------------------------------------------------------------------------

[<Literal>]
let ConStatOpModeNone = 0us
[<Literal>]
let ConStatOpModeUsbDefault = 1us
[<Literal>]
let ConStatOpModeBc = 2us
[<Literal>]
let ConStatOpModePd = 3us
[<Literal>]
let ConStatOpModeTypeC1500mA = 4us
[<Literal>]
let ConStatOpModeTypeC3000mA = 5us

[<Literal>]
let ConStatConnected = 0x0008us       // Bit 3
[<Literal>]
let ConStatPowerDirProvider = 0x0010us // Bit 4 (1=Source/Provider, 0=Sink/Consumer)

[<Literal>]
let ConStatPartnerFlagUsb = 0x0020us      // Bit 5
[<Literal>]
let ConStatPartnerFlagAltMode = 0x0040us  // Bit 6

[<Literal>]
let ConStatPartnerTypeNone = 0us
[<Literal>]
let ConStatPartnerTypeDfp = 1us
[<Literal>]
let ConStatPartnerTypeUfp = 2us
[<Literal>]
let ConStatPartnerTypeCable = 3us
[<Literal>]
let ConStatPartnerTypeCableUfp = 4us
[<Literal>]
let ConStatPartnerTypeDebug = 5us
[<Literal>]
let ConStatPartnerTypeAudio = 6us
[<Literal>]
let ConStatPartnerTypeShift = 13

[<Literal>]
let ConStatSinkPathEnabled = 0x80uy   // UCSI 2.0 status bit 87: byte 10 bit 7

// ---------------------------------------------------------------------------
// GET_CABLE_PROPERTY flags (byte 3)
// ---------------------------------------------------------------------------

[<Literal>]
let CableFlagVbus = 0x01uy
[<Literal>]
let CableFlagActive = 0x02uy
[<Literal>]
let CableFlagConfigurableDir = 0x04uy
[<Literal>]
let CablePlugTypeA = 0x00uy
[<Literal>]
let CablePlugTypeB = 0x08uy
[<Literal>]
let CablePlugTypeC = 0x10uy
[<Literal>]
let CablePlugOther = 0x18uy
[<Literal>]
let CableFlagModeSupport = 0x20uy

/// Encode SpeedSupported (uint16): exponent 0=bps, 1=Kbps, 2=Mbps, 3=Gbps.
let inline makeCableSpeed (mantissa: uint16) (exponent: int) : uint16 =
    ((mantissa &&& 0x3FFFus) <<< 2) ||| (uint16 (exponent &&& 0x3))

/// Encode CurrentCapability byte in 50mA units.
let inline makeCableCurrentMa (currentMa: int) : byte =
    byte (min 255 (max 0 (currentMa / 50)))

// ---------------------------------------------------------------------------
// GET_ERROR_STATUS bitmap (uint16 at bytes 0..1)
// ---------------------------------------------------------------------------

[<Literal>]
let ErrNone = 0x0000us
[<Literal>]
let ErrUnrecognizedCommand = 0x0001us
[<Literal>]
let ErrNonExistentConnector = 0x0002us
[<Literal>]
let ErrInvalidParams = 0x0004us
[<Literal>]
let ErrIncompatiblePartner = 0x0008us
[<Literal>]
let ErrCcCommError = 0x0010us
[<Literal>]
let ErrDeadBattery = 0x0020us
[<Literal>]
let ErrContractNegotiation = 0x0040us
[<Literal>]
let ErrOvercurrent = 0x0080us           // UCSI 2.0
[<Literal>]
let ErrUndefined = 0x0100us             // UCSI 2.0
[<Literal>]
let ErrPartnerRejectedSwap = 0x0200us   // UCSI 2.0
[<Literal>]
let ErrHardReset = 0x0400us             // UCSI 2.0
[<Literal>]
let ErrPpmPolicyConflict = 0x0800us     // UCSI 2.0
[<Literal>]
let ErrSwapRejected = 0x1000us          // UCSI 2.0

// ---------------------------------------------------------------------------
// USB PD 3.0 Fixed Supply PDO & RDO Helpers
// ---------------------------------------------------------------------------

/// Build a USB PD Fixed Supply Source PDO.
/// voltageMv in mV (50mV resolution), maxCurrentMa in mA (10mA resolution).
let makeFixedSourcePdo (voltageMv: int) (maxCurrentMa: int) (dualRolePower: bool) (usbSuspend: bool) (unconstrained: bool) (usbComm: bool) (dualRoleData: bool) : uint32 =
    let v = (uint32 (voltageMv / 50)) &&& 0x3FFu
    let c = (uint32 (maxCurrentMa / 10)) &&& 0x3FFu
    let mutable pdo = (v <<< 10) ||| c
    if dualRolePower then pdo <- pdo ||| (1u <<< 29)
    if usbSuspend then pdo <- pdo ||| (1u <<< 28)
    if unconstrained then pdo <- pdo ||| (1u <<< 27)
    if usbComm then pdo <- pdo ||| (1u <<< 26)
    if dualRoleData then pdo <- pdo ||| (1u <<< 25)
    pdo

/// Build a USB PD Fixed Supply Sink PDO.
/// voltageMv in mV (50mV resolution), opCurrentMa in mA (10mA resolution).
let makeFixedSinkPdo (voltageMv: int) (opCurrentMa: int) (dualRolePower: bool) (higherCap: bool) (unconstrained: bool) (usbComm: bool) (dualRoleData: bool) : uint32 =
    let v = (uint32 (voltageMv / 50)) &&& 0x3FFu
    let c = (uint32 (opCurrentMa / 10)) &&& 0x3FFu
    let mutable pdo = (v <<< 10) ||| c
    if dualRolePower then pdo <- pdo ||| (1u <<< 29)
    if higherCap then pdo <- pdo ||| (1u <<< 28)
    if unconstrained then pdo <- pdo ||| (1u <<< 27)
    if usbComm then pdo <- pdo ||| (1u <<< 26)
    if dualRoleData then pdo <- pdo ||| (1u <<< 25)
    pdo

let inline pdoVoltageMv (pdo: uint32) : int = int (((pdo >>> 10) &&& 0x3FFu) * 50u)
let inline pdoCurrentMa (pdo: uint32) : int = int ((pdo &&& 0x3FFu) * 10u)

/// Build a USB PD Fixed Supply Request Data Object (RDO).
let makeFixedRdo (objPos1Based: int) (opCurrentMa: int) (maxOpCurrentMa: int) (usbComm: bool) : uint32 =
    let pos = (uint32 (objPos1Based &&& 0x7)) <<< 28
    let op = ((uint32 (opCurrentMa / 10)) &&& 0x3FFu) <<< 10
    let maxOp = (uint32 (maxOpCurrentMa / 10)) &&& 0x3FFu
    let comm = if usbComm then (1u <<< 25) else 0u
    pos ||| comm ||| op ||| maxOp

// ---------------------------------------------------------------------------
// VESA DisplayPort Alt-Mode (SVID = 0xFF01) VDO Definitions
// ---------------------------------------------------------------------------

[<Literal>]
let SvidDisplayPort = 0xFF01us

[<Literal>]
let DpPinC = 0x04uy
[<Literal>]
let DpPinD = 0x08uy
[<Literal>]
let DpPinE = 0x10uy
[<Literal>]
let DpPinCDE = 0x1Cuy

[<Literal>]
let DpCapUfpD = 0x01u
[<Literal>]
let DpCapDfpD = 0x02u
[<Literal>]
let DpCapBoth = 0x03u

[<Literal>]
let DpSignalV13 = 0x0000_0004u // bits 5:2 = 0001b

[<Literal>]
let DpVdoReceptacle = 0x0000_0040u // bit 6

/// Build a DisplayPort Alt-Mode Capability VDO (MID field in GET_ALTERNATE_MODES).
let makeDpModeVdo (portCap: uint32) (receptacle: bool) (dfpPins: byte) (ufpPins: byte) : uint32 =
    let mutable vdo = (portCap &&& 0x3u) ||| DpSignalV13
    if receptacle then vdo <- vdo ||| DpVdoReceptacle
    vdo <- vdo ||| ((uint32 dfpPins) <<< 8)
    vdo <- vdo ||| ((uint32 ufpPins) <<< 16)
    vdo

// DisplayPort Status Update VDO bits
[<Literal>]
let DpStatusConnectedDfp = 0x01u
[<Literal>]
let DpStatusConnectedUfp = 0x02u
[<Literal>]
let DpStatusEnabled = 0x10u
[<Literal>]
let DpStatusHpdState = 0x80u       // Bit 7
[<Literal>]
let DpStatusIrqHpd = 0x100u        // Bit 8

// ---------------------------------------------------------------------------
// Little-endian buffer helpers (AOT-safe, zero allocations)
// ---------------------------------------------------------------------------

let inline readU16Le (buf: byte[]) (off: int) : uint16 =
    uint16 buf.[off] ||| (uint16 buf.[off + 1] <<< 8)

let inline readU32Le (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let inline readU64Le (buf: byte[]) (off: int) : uint64 =
    uint64 (readU32Le buf off) ||| (uint64 (readU32Le buf (off + 4)) <<< 32)

let inline writeU16Le (buf: byte[]) (off: int) (v: uint16) : unit =
    buf.[off] <- byte v
    buf.[off + 1] <- byte (v >>> 8)

let inline writeU32Le (buf: byte[]) (off: int) (v: uint32) : unit =
    buf.[off] <- byte v
    buf.[off + 1] <- byte (v >>> 8)
    buf.[off + 2] <- byte (v >>> 16)
    buf.[off + 3] <- byte (v >>> 24)

let inline writeU64Le (buf: byte[]) (off: int) (v: uint64) : unit =
    writeU32Le buf off (uint32 v)
    writeU32Le buf (off + 4) (uint32 (v >>> 32))
