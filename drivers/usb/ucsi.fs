module Ucsi

// ============================================================================
// Pure-F# USB Type-C Connector System Software Interface (UCSI 1.2 / 2.0)
// native rbt-os driver core.
//
// Spec / hardware basis:
//   - USB Type-C UCSI Specification v1.2 / v2.0 (OPM/PPM mailbox protocol)
//   - Linux drivers/usb/typec/ucsi/{ucsi.h,ucsi.c,displayport.c}
//   - Verified against models/ucsi/Core/UcsiController.fs (Linux 7.0 oracle)
//
// Purity & kernel-compatibility invariants:
//   - ZERO module-level mutable state; all driver state lives in UcsiState
//     records created by createState.
//   - Abstract UcsiBus callbacks run identically over kernel MMIO/OpRegion
//     accessors and `#if HOST_TEST` UcsiController harnesses.
//   - ZERO BCL dependencies beyond plain arrays, records, DUs, and loops.
//   - Bounded polling and recovery on every command and event loop.
// ============================================================================

// ============================================================================
// Mailbox layout & protocol versions (UCSI 1.2 / 2.0)
// ============================================================================

let VERSION_1_2 = 0x0120us
let VERSION_2_0 = 0x0200us

let OFF_VERSION        = 0x00   // uint16 LE (RO)
let OFF_RESERVED       = 0x02   // uint16 LE (RO)
let OFF_CCI            = 0x04   // uint32 LE (RO)
let OFF_CONTROL        = 0x08   // uint64 LE (RW, command trigger on byte 7)
let OFF_MESSAGE_IN     = 0x10   // PPM -> OPM (RO)
let OFF_MESSAGE_OUT_V1 = 0x20   // OPM -> PPM (RW, UCSI 1.2: 16 bytes)
let OFF_MESSAGE_OUT_V2 = 0x110  // OPM -> PPM (RW, UCSI 2.0: 256 bytes)

let MESSAGE_LEN_V1 = 16
let MESSAGE_LEN_V2 = 256
let MAILBOX_SIZE_V1 = 48
let MAILBOX_SIZE_V2 = 528

let MAX_CONNECTORS = 127
let DEFAULT_POLL_LIMIT = 4096
let MAX_PDO_PAGES = 8
let MAX_ALTMODE_PAGES = 8

// ============================================================================
// CCI (Command Status and Connector Change Indication) bits
// ============================================================================

let CCI_CONNECTOR_MASK   = 0x000000FEu
let CCI_CONNECTOR_SHIFT  = 1
let CCI_DATA_LEN_MASK    = 0x0000FF00u
let CCI_DATA_LEN_SHIFT   = 8

let CCI_NOT_SUPPORTED    = 0x02000000u  // bit 25
let CCI_CANCEL_COMPLETE  = 0x04000000u  // bit 26
let CCI_RESET_COMPLETE   = 0x08000000u  // bit 27
let CCI_BUSY             = 0x10000000u  // bit 28
let CCI_ACK_COMMAND      = 0x20000000u  // bit 29
let CCI_ERROR            = 0x40000000u  // bit 30
let CCI_COMMAND_COMPLETE = 0x80000000u  // bit 31

let cciConnector (cci: uint32) : int =
    int ((cci &&& CCI_CONNECTOR_MASK) >>> CCI_CONNECTOR_SHIFT)

let cciDataLength (cci: uint32) : int =
    int ((cci &&& CCI_DATA_LEN_MASK) >>> CCI_DATA_LEN_SHIFT)

let cciNotSupported (cci: uint32) : bool = (cci &&& CCI_NOT_SUPPORTED) <> 0u
let cciCancelComplete (cci: uint32) : bool = (cci &&& CCI_CANCEL_COMPLETE) <> 0u
let cciResetComplete (cci: uint32) : bool = (cci &&& CCI_RESET_COMPLETE) <> 0u
let cciBusy (cci: uint32) : bool = (cci &&& CCI_BUSY) <> 0u
let cciAckCommand (cci: uint32) : bool = (cci &&& CCI_ACK_COMMAND) <> 0u
let cciError (cci: uint32) : bool = (cci &&& CCI_ERROR) <> 0u
let cciCommandComplete (cci: uint32) : bool = (cci &&& CCI_COMMAND_COMPLETE) <> 0u

// ============================================================================
// CONTROL command opcodes & arguments
// ============================================================================

let CMD_PPM_RESET                = 0x01uy
let CMD_CANCEL                   = 0x02uy
let CMD_CONNECTOR_RESET          = 0x03uy
let CMD_ACK_CC_CI                = 0x04uy
let CMD_SET_NOTIFICATION_ENABLE  = 0x05uy
let CMD_GET_CAPABILITY           = 0x06uy
let CMD_GET_CONNECTOR_CAPABILITY = 0x07uy
let CMD_SET_UOM                  = 0x08uy
let CMD_SET_UOR                  = 0x09uy
let CMD_SET_PDM                  = 0x0Auy
let CMD_SET_PDR                  = 0x0Buy
let CMD_GET_ALTERNATE_MODES      = 0x0Cuy
let CMD_GET_CAM_SUPPORTED        = 0x0Duy
let CMD_GET_CURRENT_CAM          = 0x0Euy
let CMD_SET_NEW_CAM              = 0x0Fuy
let CMD_GET_PDOS                 = 0x10uy
let CMD_GET_CABLE_PROPERTY       = 0x11uy
let CMD_GET_CONNECTOR_STATUS     = 0x12uy
let CMD_GET_ERROR_STATUS         = 0x13uy

let ACK_CONNECTOR_CHANGE = 0x00010000UL
let ACK_COMMAND_COMPLETE = 0x00020000UL
let CONNECTOR_RESET_DATA = 0x00800000UL  // UCSI 2.0+: 1=data reset, 0=hard reset

// ============================================================================
// Notification enable & ConnectorStatusChange bitfields
// ============================================================================

let NTFY_CMD_COMPLETE             = 0x0001us
let NTFY_EXT_SUPPLY_CHANGE        = 0x0002us
let NTFY_PWR_OPMODE_CHANGE        = 0x0004us
let NTFY_ATTENTION                = 0x0008us  // UCSI 2.0
let NTFY_SUPPORTED_PROVIDER_CAPS  = 0x0020us
let NTFY_PWR_LEVEL_CHANGE         = 0x0040us
let NTFY_PD_RESET_COMPLETE        = 0x0080us
let NTFY_CAM_CHANGE               = 0x0100us
let NTFY_BATTERY_CHARGING_CHANGE  = 0x0200us
let NTFY_PARTNER_CHANGE           = 0x0800us
let NTFY_POWER_DIR_CHANGE         = 0x1000us
let NTFY_SINK_PATH_STATUS_CHANGE  = 0x2000us  // UCSI 2.0
let NTFY_CONNECT_CHANGE           = 0x4000us
let NTFY_ERROR                    = 0x8000us

let ALL_NOTIFICATIONS_V12 =
    NTFY_CMD_COMPLETE
    ||| NTFY_EXT_SUPPLY_CHANGE
    ||| NTFY_PWR_OPMODE_CHANGE
    ||| NTFY_SUPPORTED_PROVIDER_CAPS
    ||| NTFY_PWR_LEVEL_CHANGE
    ||| NTFY_PD_RESET_COMPLETE
    ||| NTFY_CAM_CHANGE
    ||| NTFY_BATTERY_CHARGING_CHANGE
    ||| NTFY_PARTNER_CHANGE
    ||| NTFY_POWER_DIR_CHANGE
    ||| NTFY_CONNECT_CHANGE
    ||| NTFY_ERROR

let ALL_NOTIFICATIONS_V20 =
    ALL_NOTIFICATIONS_V12
    ||| NTFY_ATTENTION
    ||| NTFY_SINK_PATH_STATUS_CHANGE

// ============================================================================
// GET_CAPABILITY & GET_CONNECTOR_CAPABILITY bits
// ============================================================================

let CAP_ATTR_DISABLED_STATE   = 0x00000001u
let CAP_ATTR_BATTERY_CHARGING = 0x00000002u
let CAP_ATTR_USB_PD           = 0x00000004u
let CAP_ATTR_TYPEC_CURRENT    = 0x00000040u
let CAP_ATTR_PWR_SRC_AC       = 0x00000100u
let CAP_ATTR_PWR_SRC_OTHER    = 0x00000400u
let CAP_ATTR_PWR_SRC_VBUS     = 0x00004000u

let CAP_FEAT_SET_UOM          = 0x00000001u
let CAP_FEAT_SET_PDM          = 0x00000002u
let CAP_FEAT_ALT_MODE_DETAILS = 0x00000004u
let CAP_FEAT_ALT_MODE_OVERRIDE = 0x00000008u
let CAP_FEAT_PDO_DETAILS      = 0x00000010u
let CAP_FEAT_CABLE_DETAILS    = 0x00000020u
let CAP_FEAT_EXT_SUPPLY_NTFY  = 0x00000040u
let CAP_FEAT_PD_RESET_NTFY    = 0x00000080u

let CONCAP_OP_RP_ONLY      = 0x01uy
let CONCAP_OP_RD_ONLY      = 0x02uy
let CONCAP_OP_DRP          = 0x04uy
let CONCAP_OP_ANALOG_AUDIO = 0x08uy
let CONCAP_OP_DEBUG_ACC    = 0x10uy
let CONCAP_OP_USB2         = 0x20uy
let CONCAP_OP_USB3         = 0x40uy
let CONCAP_OP_ALT_MODE     = 0x80uy

let CONCAP_FLAG_PROVIDER    = 0x01uy
let CONCAP_FLAG_CONSUMER    = 0x02uy
let CONCAP_FLAG_SWAP_TO_DFP = 0x04uy
let CONCAP_FLAG_SWAP_TO_UFP = 0x08uy
let CONCAP_FLAG_SWAP_TO_SRC = 0x10uy
let CONCAP_FLAG_SWAP_TO_SNK = 0x20uy

// ============================================================================
// Role bits, Alt-Mode recipients, status flags, cable flags, error bits
// ============================================================================

let UOR_DFP            = 0x01uy
let UOR_UFP            = 0x02uy
let UOR_ACCEPT_DR_SWAP = 0x04uy

let PDR_PROVIDER       = 0x01uy
let PDR_CONSUMER       = 0x02uy
let PDR_ACCEPT_PR_SWAP = 0x04uy

let ALTMODE_RECIP_CONNECTOR        = 0uy
let ALTMODE_RECIP_SOP              = 1uy
let ALTMODE_RECIP_SOP_PRIME        = 2uy
let ALTMODE_RECIP_SOP_DOUBLE_PRIME = 3uy

let CONSTAT_OPMODE_NONE         = 0us
let CONSTAT_OPMODE_USB_DEFAULT  = 1us
let CONSTAT_OPMODE_BC           = 2us
let CONSTAT_OPMODE_PD           = 3us
let CONSTAT_OPMODE_TYPEC_1500MA = 4us
let CONSTAT_OPMODE_TYPEC_3000MA = 5us

let CONSTAT_CONNECTED           = 0x0008us
let CONSTAT_POWER_DIR_PROVIDER  = 0x0010us
let CONSTAT_PARTNER_FLAG_USB    = 0x0020us
let CONSTAT_PARTNER_FLAG_ALTMODE = 0x0040us
let CONSTAT_PARTNER_TYPE_SHIFT  = 13

let CONSTAT_PARTNER_NONE      = 0us
let CONSTAT_PARTNER_DFP       = 1us
let CONSTAT_PARTNER_UFP       = 2us
let CONSTAT_PARTNER_CABLE     = 3us
let CONSTAT_PARTNER_CABLE_UFP = 4us
let CONSTAT_PARTNER_DEBUG     = 5us
let CONSTAT_PARTNER_AUDIO     = 6us

let CONSTAT_ORIENT_REVERSED_V20 = 0x40uy
let CONSTAT_SINK_PATH_EN_V20    = 0x80uy

let CABLE_FLAG_VBUS             = 0x01uy
let CABLE_FLAG_ACTIVE           = 0x02uy
let CABLE_FLAG_CONFIGURABLE_DIR = 0x04uy
let CABLE_PLUG_MASK             = 0x18uy
let CABLE_FLAG_MODE_SUPPORT     = 0x20uy

let ERR_NONE                 = 0x0000us
let ERR_UNRECOGNIZED_COMMAND = 0x0001us
let ERR_NON_EXISTENT_CONN    = 0x0002us
let ERR_INVALID_PARAMS       = 0x0004us
let ERR_INCOMPATIBLE_PARTNER = 0x0008us
let ERR_CC_COMM_ERROR        = 0x0010us
let ERR_DEAD_BATTERY         = 0x0020us
let ERR_CONTRACT_NEGOTIATION = 0x0040us
let ERR_OVERCURRENT          = 0x0080us
let ERR_UNDEFINED            = 0x0100us
let ERR_PARTNER_REJECTED_SWAP = 0x0200us
let ERR_HARD_RESET           = 0x0400us
let ERR_PPM_POLICY_CONFLICT  = 0x0800us
let ERR_SWAP_REJECTED        = 0x1000us

// VESA DisplayPort Alt-Mode (SVID = 0xFF01)
let SVID_DISPLAYPORT  = 0xFF01us
let DP_PIN_C          = 0x04uy
let DP_PIN_D          = 0x08uy
let DP_PIN_E          = 0x10uy
let DP_PIN_CDE        = 0x1Cuy
let DP_CAP_UFP_D      = 0x01u
let DP_CAP_DFP_D      = 0x02u
let DP_CAP_BOTH       = 0x03u
let DP_VDO_RECEPTACLE = 0x00000040u

// ============================================================================
// Abstract MMIO / mailbox bus interface
// ============================================================================

/// Abstract UCSI mailbox bus. Kernel code binds regRd16/regRd32/regRd64/
/// regWr64/regRd8/regWr8/cpuRelax (or ACPI OpRegion accessors); host tests
/// bind UcsiController callbacks directly.
type UcsiBus =
    { ReadByte: int -> byte
      WriteByte: int -> byte -> unit
      Read16: int -> uint16
      Read32: int -> uint32
      Read64: int -> uint64
      Write64: int -> uint64 -> unit
      Relax: unit -> unit }

// ============================================================================
// Pure-F# little-endian helpers
// ============================================================================

let rdU16 (buf: byte[]) (off: int) : uint16 =
    uint16 buf.[off] ||| (uint16 buf.[off + 1] <<< 8)

let rdU24 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)

let rdU32 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private copyBytes (src: byte[]) (len: int) : byte[] =
    let n = if len < 0 then 0 elif len > src.Length then src.Length else len
    let out = Array.zeroCreate<byte> n
    let mutable i = 0
    while i < n do
        out.[i] <- src.[i]
        i <- i + 1
    out

// ============================================================================
// Error, Result, and decoded UCSI data types
// ============================================================================

type UcsiError =
    | UcsiErrDeviceGone
    | UcsiErrInvalidVersion of uint16
    | UcsiErrNotInitialized
    | UcsiErrInvalidConnector of int
    | UcsiErrInvalidParams
    | UcsiErrNotSupported of byte
    | UcsiErrBusy
    | UcsiErrTimeout of byte
    | UcsiErrAckFailed of uint32
    | UcsiErrResetTimeout
    | UcsiErrCommand of uint16
    | UcsiErrCapDenied
    | UcsiErrCapRevoked

type UcsiResult<'T> =
    | UcsiOk of 'T
    | UcsiErr of UcsiError

type UcsiCapability =
    { Attributes: uint32
      NumConnectors: int
      Features: uint32
      NumAltModes: int
      BcdBcVersion: uint16
      BcdPdVersion: uint16
      BcdTypeCVersion: uint16 }

type UcsiConnectorCapability =
    { OperationMode: byte
      Flags: byte
      ExtendedFlags: uint16
      IsDrp: bool
      SupportsUsb2: bool
      SupportsUsb3: bool
      SupportsAltMode: bool
      CanProvide: bool
      CanConsume: bool
      CanSwapToDfp: bool
      CanSwapToUfp: bool
      CanSwapToSrc: bool
      CanSwapToSnk: bool }

type UcsiPdo =
    { Raw: uint32
      IsSource: bool
      IsFixedSupply: bool
      VoltageMv: int
      CurrentMa: int
      DualRolePower: bool
      UnconstrainedPower: bool
      UsbCommCapable: bool
      DualRoleData: bool }

type UcsiAltModeInfo =
    { Svid: uint16
      Mid: uint32
      IsDisplayPort: bool }

type UcsiDpAltModeInfo =
    { CamIndex: int
      Mid: uint32
      PortCap: uint32
      IsReceptacle: bool
      DfpPinMask: byte
      UfpPinMask: byte
      IsActive: bool }

type UcsiCableInfo =
    { SpeedSupported: uint16
      CurrentCapabilityMa: int
      VbusInCable: bool
      IsActive: bool
      ConfigurableDirection: bool
      PlugType: byte
      ModeSupport: bool
      Latency: byte }

type UcsiConnectorStatus =
    { StatusChange: uint16
      PowerOpMode: uint16
      Connected: bool
      IsProvider: bool
      PartnerUsb: bool
      PartnerAltMode: bool
      PartnerType: uint16
      Rdo: uint32
      RdoObjPos: int
      RdoOpCurrentMa: int
      RdoMaxCurrentMa: int
      BcStatus: byte
      OrientationReversed: bool
      SinkPathEnabled: bool }

type UcsiPortState =
    { Index: int
      mutable CapValid: bool
      mutable Capability: UcsiConnectorCapability
      mutable StatusValid: bool
      mutable Status: UcsiConnectorStatus
      mutable NegotiatedMv: int
      mutable NegotiatedMa: int
      mutable LocalSourcePdos: UcsiPdo[]
      mutable LocalSinkPdos: UcsiPdo[]
      mutable PartnerSourcePdos: UcsiPdo[]
      mutable PartnerSinkPdos: UcsiPdo[]
      mutable LocalAltModes: UcsiAltModeInfo[]
      mutable PartnerAltModes: UcsiAltModeInfo[]
      mutable CamSupportedMask: byte
      mutable ActiveCam: int
      mutable DpAltMode: UcsiDpAltModeInfo option
      mutable Cable: UcsiCableInfo option
      mutable LastError: uint16
      mutable EventCount: int }

type UcsiConnectorEvent =
    { Connector: int
      StatusChange: uint16
      Connected: bool
      ConnectChanged: bool
      PowerRoleChanged: bool
      PowerLevelChanged: bool
      PowerOpModeChanged: bool
      PartnerChanged: bool
      CamChanged: bool
      PdResetComplete: bool
      Attention: bool
      ErrorFlagged: bool
      ErrorStatus: uint16
      RefreshError: UcsiError option
      HasDisplayPort: bool
      NegotiatedMv: int
      NegotiatedMa: int }

/// Immutable port snapshot exported to platform power / display consumers.
type UcsiPortSnapshot =
    { Index: int
      CapValid: bool
      Capability: UcsiConnectorCapability
      StatusValid: bool
      Status: UcsiConnectorStatus
      NegotiatedMv: int
      NegotiatedMa: int
      LocalSourcePdos: UcsiPdo[]
      LocalSinkPdos: UcsiPdo[]
      PartnerSourcePdos: UcsiPdo[]
      PartnerSinkPdos: UcsiPdo[]
      LocalAltModes: UcsiAltModeInfo[]
      PartnerAltModes: UcsiAltModeInfo[]
      CamSupportedMask: byte
      ActiveCam: int
      HasDisplayPort: bool
      DpAltMode: UcsiDpAltModeInfo option
      Cable: UcsiCableInfo option
      LastError: uint16
      EventCount: int }

/// Immutable controller-wide snapshot.
type UcsiSnapshot =
    { Version: uint16
      ConnectorCount: int
      Initialized: bool
      NotificationMask: uint16
      Capabilities: UcsiCapability
      Ports: UcsiPortSnapshot[]
      IrqCount: int
      EventCount: int
      ErrorCount: int
      TimeoutCount: int
      RecoveryCount: int
      LastError: uint16 }

/// Focused PD power snapshot for platform power/battery consumers.
type UcsiPowerStatus =
    { Connector: int
      Connected: bool
      IsProvider: bool
      PowerOpMode: uint16
      NegotiatedMv: int
      NegotiatedMa: int
      Rdo: uint32
      SinkPathEnabled: bool
      PartnerSourcePdos: UcsiPdo[]
      PartnerSinkPdos: UcsiPdo[] }

/// Focused DisplayPort Alt-Mode snapshot for display/TC consumers.
type UcsiDisplayPortStatus =
    { Connector: int
      Connected: bool
      PartnerSupportsAltMode: bool
      HasDisplayPort: bool
      ActiveCam: int
      DpAltMode: UcsiDpAltModeInfo option
      OrientationReversed: bool }

/// Capability token gating reads, role/alt-mode control, and resets.
type UcsiCap =
    { CanRead: bool
      CanControl: bool
      CanReset: bool
      Revoked: bool
      AllPorts: bool
      PortMask: uint32 }

type UcsiState =
    { Bus: UcsiBus
      mutable Version: uint16
      mutable MessageLen: int
      mutable OffMessageOut: int
      mutable PollLimit: int
      mutable Initialized: bool
      mutable NotificationMask: uint16
      mutable Capabilities: UcsiCapability
      mutable Ports: UcsiPortState[]
      mutable IrqPending: bool
      mutable IrqCount: int
      mutable EventCount: int
      mutable ErrorCount: int
      mutable TimeoutCount: int
      mutable RecoveryCount: int
      mutable LastError: uint16 }

let private copyPdos (src: UcsiPdo[]) : UcsiPdo[] =
    let out = Array.zeroCreate<UcsiPdo> src.Length
    let mutable i = 0
    while i < src.Length do
        out.[i] <- src.[i]
        i <- i + 1
    out

let private copyAltModes (src: UcsiAltModeInfo[]) : UcsiAltModeInfo[] =
    let out = Array.zeroCreate<UcsiAltModeInfo> src.Length
    let mutable i = 0
    while i < src.Length do
        out.[i] <- src.[i]
        i <- i + 1
    out

// ============================================================================
// Decoders & defaults
// ============================================================================

let emptyCapability : UcsiCapability =
    { Attributes = 0u
      NumConnectors = 0
      Features = 0u
      NumAltModes = 0
      BcdBcVersion = 0us
      BcdPdVersion = 0us
      BcdTypeCVersion = 0us }

let emptyConnectorCapability : UcsiConnectorCapability =
    { OperationMode = 0uy
      Flags = 0uy
      ExtendedFlags = 0us
      IsDrp = false
      SupportsUsb2 = false
      SupportsUsb3 = false
      SupportsAltMode = false
      CanProvide = false
      CanConsume = false
      CanSwapToDfp = false
      CanSwapToUfp = false
      CanSwapToSrc = false
      CanSwapToSnk = false }

let emptyConnectorStatus : UcsiConnectorStatus =
    { StatusChange = 0us
      PowerOpMode = CONSTAT_OPMODE_NONE
      Connected = false
      IsProvider = false
      PartnerUsb = false
      PartnerAltMode = false
      PartnerType = CONSTAT_PARTNER_NONE
      Rdo = 0u
      RdoObjPos = 0
      RdoOpCurrentMa = 0
      RdoMaxCurrentMa = 0
      BcStatus = 0uy
      OrientationReversed = false
      SinkPathEnabled = false }

let private makePortState (index1Based: int) : UcsiPortState =
    { Index = index1Based
      CapValid = false
      Capability = emptyConnectorCapability
      StatusValid = false
      Status = emptyConnectorStatus
      NegotiatedMv = 0
      NegotiatedMa = 0
      LocalSourcePdos = [||]
      LocalSinkPdos = [||]
      PartnerSourcePdos = [||]
      PartnerSinkPdos = [||]
      LocalAltModes = [||]
      PartnerAltModes = [||]
      CamSupportedMask = 0uy
      ActiveCam = -1
      DpAltMode = None
      Cable = None
      LastError = ERR_NONE
      EventCount = 0 }

let createState (bus: UcsiBus) : UcsiState =
    { Bus = bus
      Version = 0us
      MessageLen = MESSAGE_LEN_V1
      OffMessageOut = OFF_MESSAGE_OUT_V1
      PollLimit = DEFAULT_POLL_LIMIT
      Initialized = false
      NotificationMask = 0us
      Capabilities = emptyCapability
      Ports = [||]
      IrqPending = false
      IrqCount = 0
      EventCount = 0
      ErrorCount = 0
      TimeoutCount = 0
      RecoveryCount = 0
      LastError = ERR_NONE }

let decodePdo (raw: uint32) (isSource: bool) : UcsiPdo =
    let isFixed = ((raw >>> 30) &&& 0x3u) = 0u
    { Raw = raw
      IsSource = isSource
      IsFixedSupply = isFixed
      VoltageMv = if isFixed then int (((raw >>> 10) &&& 0x3FFu) * 50u) else 0
      CurrentMa = if isFixed then int ((raw &&& 0x3FFu) * 10u) else 0
      DualRolePower = (raw &&& (1u <<< 29)) <> 0u
      UnconstrainedPower = (raw &&& (1u <<< 27)) <> 0u
      UsbCommCapable = (raw &&& (1u <<< 26)) <> 0u
      DualRoleData = (raw &&& (1u <<< 25)) <> 0u }

let decodeDpAltMode (camIdx: int) (mid: uint32) (activeCam: int) : UcsiDpAltModeInfo =
    { CamIndex = camIdx
      Mid = mid
      PortCap = mid &&& 0x3u
      IsReceptacle = (mid &&& DP_VDO_RECEPTACLE) <> 0u
      DfpPinMask = byte ((mid >>> 8) &&& 0xFFu)
      UfpPinMask = byte ((mid >>> 16) &&& 0xFFu)
      IsActive = (activeCam >= 0 && activeCam = camIdx) }

let rdoObjectPos (rdo: uint32) : int = int ((rdo >>> 28) &&& 0x7u)
let rdoOpCurrentMa (rdo: uint32) : int = int (((rdo >>> 10) &&& 0x3FFu) * 10u)
let rdoMaxCurrentMa (rdo: uint32) : int = int ((rdo &&& 0x3FFu) * 10u)

let decodeCapability (buf: byte[]) : UcsiResult<UcsiCapability> =
    if buf.Length < 16 then
        UcsiErr UcsiErrInvalidParams
    else
        UcsiOk
            { Attributes = rdU32 buf 0
              NumConnectors = int buf.[4]
              Features = rdU24 buf 5
              NumAltModes = int buf.[8]
              BcdBcVersion = rdU16 buf 10
              BcdPdVersion = rdU16 buf 12
              BcdTypeCVersion = rdU16 buf 14 }

let decodeConnectorCapability (buf: byte[]) : UcsiResult<UcsiConnectorCapability> =
    if buf.Length < 2 then
        UcsiErr UcsiErrInvalidParams
    else
        let op = buf.[0]
        let fl = buf.[1]
        let ext = if buf.Length >= 4 then rdU16 buf 2 else 0us
        UcsiOk
            { OperationMode = op
              Flags = fl
              ExtendedFlags = ext
              IsDrp = (op &&& CONCAP_OP_DRP) <> 0uy
              SupportsUsb2 = (op &&& CONCAP_OP_USB2) <> 0uy
              SupportsUsb3 = (op &&& CONCAP_OP_USB3) <> 0uy
              SupportsAltMode = (op &&& CONCAP_OP_ALT_MODE) <> 0uy
              CanProvide = (fl &&& CONCAP_FLAG_PROVIDER) <> 0uy
              CanConsume = (fl &&& CONCAP_FLAG_CONSUMER) <> 0uy
              CanSwapToDfp = (fl &&& CONCAP_FLAG_SWAP_TO_DFP) <> 0uy
              CanSwapToUfp = (fl &&& CONCAP_FLAG_SWAP_TO_UFP) <> 0uy
              CanSwapToSrc = (fl &&& CONCAP_FLAG_SWAP_TO_SRC) <> 0uy
              CanSwapToSnk = (fl &&& CONCAP_FLAG_SWAP_TO_SNK) <> 0uy }

let decodeConnectorStatus (buf: byte[]) : UcsiResult<UcsiConnectorStatus> =
    if buf.Length < 9 then
        UcsiErr UcsiErrInvalidParams
    else
        let chg = rdU16 buf 0
        let fl = rdU16 buf 2
        let rdo = rdU32 buf 4
        let bc = buf.[8] &&& 0x03uy
        let extByte10 = if buf.Length >= 11 then buf.[10] else 0uy
        UcsiOk
            { StatusChange = chg
              PowerOpMode = fl &&& 0x0007us
              Connected = (fl &&& CONSTAT_CONNECTED) <> 0us
              IsProvider = (fl &&& CONSTAT_POWER_DIR_PROVIDER) <> 0us
              PartnerUsb = (fl &&& CONSTAT_PARTNER_FLAG_USB) <> 0us
              PartnerAltMode = (fl &&& CONSTAT_PARTNER_FLAG_ALTMODE) <> 0us
              PartnerType = (fl >>> CONSTAT_PARTNER_TYPE_SHIFT) &&& 0x0007us
              Rdo = rdo
              RdoObjPos = rdoObjectPos rdo
              RdoOpCurrentMa = rdoOpCurrentMa rdo
              RdoMaxCurrentMa = rdoMaxCurrentMa rdo
              BcStatus = bc
              OrientationReversed = (extByte10 &&& CONSTAT_ORIENT_REVERSED_V20) <> 0uy
              SinkPathEnabled = (extByte10 &&& CONSTAT_SINK_PATH_EN_V20) <> 0uy }

let decodeCableInfo (buf: byte[]) : UcsiCableInfo option =
    if buf.Length < 5 then
        None
    else
        let fl = buf.[3]
        Some
            { SpeedSupported = rdU16 buf 0
              CurrentCapabilityMa = int buf.[2] * 50
              VbusInCable = (fl &&& CABLE_FLAG_VBUS) <> 0uy
              IsActive = (fl &&& CABLE_FLAG_ACTIVE) <> 0uy
              ConfigurableDirection = (fl &&& CABLE_FLAG_CONFIGURABLE_DIR) <> 0uy
              PlugType = fl &&& CABLE_PLUG_MASK
              ModeSupport = (fl &&& CABLE_FLAG_MODE_SUPPORT) <> 0uy
              Latency = buf.[4] &&& 0x0Fuy }

// ============================================================================
// Control word builders
// ============================================================================

let ctrlPpmReset () : uint64 = uint64 CMD_PPM_RESET
let ctrlCancel () : uint64 = uint64 CMD_CANCEL

let ctrlConnectorReset (con: int) (isDataReset: bool) : uint64 =
    uint64 CMD_CONNECTOR_RESET
    ||| ((uint64 (con &&& 0x7F)) <<< 16)
    ||| (if isDataReset then CONNECTOR_RESET_DATA else 0UL)

let ctrlAckCcCi (ackCi: bool) (ackCc: bool) : uint64 =
    uint64 CMD_ACK_CC_CI
    ||| (if ackCi then ACK_CONNECTOR_CHANGE else 0UL)
    ||| (if ackCc then ACK_COMMAND_COMPLETE else 0UL)

let ctrlSetNotificationEnable (mask: uint16) : uint64 =
    uint64 CMD_SET_NOTIFICATION_ENABLE ||| ((uint64 mask) <<< 16)

let ctrlGetCapability () : uint64 = uint64 CMD_GET_CAPABILITY

let ctrlGetConnectorCapability (con: int) : uint64 =
    uint64 CMD_GET_CONNECTOR_CAPABILITY ||| ((uint64 (con &&& 0x7F)) <<< 16)

let ctrlSetUom (con: int) (role: byte) : uint64 =
    uint64 CMD_SET_UOM ||| ((uint64 (con &&& 0x7F)) <<< 16) ||| ((uint64 role) <<< 23)

let ctrlSetUor (con: int) (role: byte) : uint64 =
    uint64 CMD_SET_UOR ||| ((uint64 (con &&& 0x7F)) <<< 16) ||| ((uint64 role) <<< 23)

let ctrlSetPdm (con: int) (role: byte) : uint64 =
    uint64 CMD_SET_PDM ||| ((uint64 (con &&& 0x7F)) <<< 16) ||| ((uint64 role) <<< 23)

let ctrlSetPdr (con: int) (role: byte) : uint64 =
    uint64 CMD_SET_PDR ||| ((uint64 (con &&& 0x7F)) <<< 16) ||| ((uint64 role) <<< 23)

let ctrlGetAlternateModes (recipient: byte) (con: int) (offset: int) (numModes: int) : uint64 =
    let countField = if numModes < 1 then 0 else if numModes > 2 then 1 else (numModes - 1)
    uint64 CMD_GET_ALTERNATE_MODES
    ||| ((uint64 recipient) <<< 16)
    ||| ((uint64 (con &&& 0x7F)) <<< 24)
    ||| ((uint64 (offset &&& 0xFF)) <<< 32)
    ||| ((uint64 countField) <<< 40)

let ctrlGetCamSupported (con: int) : uint64 =
    uint64 CMD_GET_CAM_SUPPORTED ||| ((uint64 (con &&& 0x7F)) <<< 16)

let ctrlGetCurrentCam (con: int) : uint64 =
    uint64 CMD_GET_CURRENT_CAM ||| ((uint64 (con &&& 0x7F)) <<< 16)

let ctrlSetNewCam (con: int) (enter: bool) (camIdx: int) (amSpecific: uint32) : uint64 =
    uint64 CMD_SET_NEW_CAM
    ||| ((uint64 (con &&& 0x7F)) <<< 16)
    ||| (if enter then (1UL <<< 23) else 0UL)
    ||| ((uint64 (camIdx &&& 0xFF)) <<< 24)
    ||| ((uint64 amSpecific) <<< 32)

let ctrlGetPdos (con: int) (isPartner: bool) (offset: int) (numPdos: int) (isSource: bool) : uint64 =
    let countField = if numPdos < 1 then 0 else if numPdos > 4 then 3 else (numPdos - 1)
    uint64 CMD_GET_PDOS
    ||| ((uint64 (con &&& 0x7F)) <<< 16)
    ||| (if isPartner then (1UL <<< 23) else 0UL)
    ||| ((uint64 (offset &&& 0xFF)) <<< 24)
    ||| ((uint64 countField) <<< 32)
    ||| (if isSource then (1UL <<< 34) else 0UL)

let ctrlGetCableProperty (con: int) : uint64 =
    uint64 CMD_GET_CABLE_PROPERTY ||| ((uint64 (con &&& 0x7F)) <<< 16)

let ctrlGetConnectorStatus (con: int) : uint64 =
    uint64 CMD_GET_CONNECTOR_STATUS ||| ((uint64 (con &&& 0x7F)) <<< 16)

let ctrlGetErrorStatus () : uint64 = uint64 CMD_GET_ERROR_STATUS

// ============================================================================
// Low-level mailbox I/O & bounded recovery engine
// ============================================================================

let readCci (state: UcsiState) : uint32 =
    state.Bus.Read32 OFF_CCI

let readVersion (state: UcsiState) : uint16 =
    state.Bus.Read16 OFF_VERSION

let private readMessageIn (state: UcsiState) (len: int) : byte[] =
    let maxLen = if state.MessageLen > 0 then state.MessageLen else MESSAGE_LEN_V1
    let n = if len < 0 then 0 elif len > maxLen then maxLen else len
    let buf = Array.zeroCreate<byte> n
    let mutable i = 0
    while i < n do
        buf.[i] <- state.Bus.ReadByte (OFF_MESSAGE_IN + i)
        i <- i + 1
    buf

let private waitCci (state: UcsiState) (mask: uint32) : UcsiResult<uint32> =
    let limit = if state.PollLimit > 0 then state.PollLimit else DEFAULT_POLL_LIMIT
    let mutable i = 0
    let mutable found = false
    let mutable resultCci = 0u
    let mutable gone = false
    while not found && not gone && i < limit do
        let cci = readCci state
        if cci = 0xFFFFFFFFu then
            gone <- true
        elif (cci &&& mask) <> 0u then
            found <- true
            resultCci <- cci
        else
            state.Bus.Relax ()
            i <- i + 1
    if gone then UcsiErr UcsiErrDeviceGone
    elif found then UcsiOk resultCci
    else UcsiErr (UcsiErrTimeout 0uy)

let private waitNotBusy (state: UcsiState) : UcsiResult<uint32> =
    let limit = if state.PollLimit > 0 then state.PollLimit else DEFAULT_POLL_LIMIT
    let mutable i = 0
    let mutable ready = false
    let mutable lastCci = 0u
    let mutable gone = false
    while not ready && not gone && i < limit do
        let cci = readCci state
        if cci = 0xFFFFFFFFu then
            gone <- true
        elif (cci &&& CCI_BUSY) = 0u then
            ready <- true
            lastCci <- cci
        else
            state.Bus.Relax ()
            i <- i + 1
    if gone then UcsiErr UcsiErrDeviceGone
    elif ready then UcsiOk lastCci
    else UcsiErr UcsiErrBusy

/// Issue raw ACK_CC_CI and wait (bounded) for CCI_ACK_COMMAND.
let ackCcCi (state: UcsiState) (ackCi: bool) (ackCc: bool) : UcsiResult<uint32> =
    state.Bus.Write64 OFF_CONTROL (ctrlAckCcCi ackCi ackCc)
    match waitCci state CCI_ACK_COMMAND with
    | UcsiOk cci -> UcsiOk cci
    | UcsiErr UcsiErrDeviceGone -> UcsiErr UcsiErrDeviceGone
    | UcsiErr _ ->
        let cci = readCci state
        UcsiErr (UcsiErrAckFailed cci)

/// Issue raw CANCEL and wait (bounded) for CCI_CANCEL_COMPLETE.
let cancel (state: UcsiState) : UcsiResult<uint32> =
    state.Bus.Write64 OFF_CONTROL (ctrlCancel ())
    match waitCci state CCI_CANCEL_COMPLETE with
    | UcsiOk cci ->
        // Acknowledge command completion if PPM asserted CCI_COMMAND_COMPLETE.
        if cciCommandComplete cci then
            let _ = ackCcCi state false true
            ()
        UcsiOk cci
    | UcsiErr UcsiErrDeviceGone -> UcsiErr UcsiErrDeviceGone
    | UcsiErr _ -> UcsiErr (UcsiErrTimeout CMD_CANCEL)

/// Issue PPM_RESET and wait (bounded) for CCI_RESET_COMPLETE.
/// Per UCSI spec, PPM_RESET clears notification mask and does not require ACK_CC_CI.
let ppmReset (state: UcsiState) : UcsiResult<uint32> =
    state.Bus.Write64 OFF_CONTROL (ctrlPpmReset ())
    match waitCci state CCI_RESET_COMPLETE with
    | UcsiOk cci ->
        state.NotificationMask <- 0us
        state.LastError <- ERR_NONE
        state.IrqPending <- false
        UcsiOk cci
    | UcsiErr UcsiErrDeviceGone -> UcsiErr UcsiErrDeviceGone
    | UcsiErr _ ->
        state.TimeoutCount <- state.TimeoutCount + 1
        UcsiErr UcsiErrResetTimeout

/// Non-recursive GET_ERROR_STATUS read used both directly and during CCI_ERROR recovery.
let private fetchErrorStatusRaw (state: UcsiState) : UcsiResult<uint16> =
    match waitNotBusy state with
    | UcsiErr e -> UcsiErr e
    | UcsiOk _ ->
        state.Bus.Write64 OFF_CONTROL (ctrlGetErrorStatus ())
        let doneMask = CCI_COMMAND_COMPLETE ||| CCI_ERROR ||| CCI_NOT_SUPPORTED
        match waitCci state doneMask with
        | UcsiErr UcsiErrDeviceGone -> UcsiErr UcsiErrDeviceGone
        | UcsiErr _ ->
            state.TimeoutCount <- state.TimeoutCount + 1
            let _ = cancel state
            state.RecoveryCount <- state.RecoveryCount + 1
            UcsiErr (UcsiErrTimeout CMD_GET_ERROR_STATUS)
        | UcsiOk cci ->
            let len = cciDataLength cci
            let payload = if cciCommandComplete cci && not (cciError cci) && len >= 2 then readMessageIn state len else [||]
            let _ = ackCcCi state false true
            if cciNotSupported cci then
                UcsiErr (UcsiErrNotSupported CMD_GET_ERROR_STATUS)
            elif cciError cci then
                UcsiErr (UcsiErrCommand ERR_UNDEFINED)
            elif payload.Length < 2 then
                UcsiOk ERR_NONE
            else
                UcsiOk (rdU16 payload 0)

let getErrorStatus (state: UcsiState) : UcsiResult<uint16> =
    match fetchErrorStatusRaw state with
    | UcsiOk errMask ->
        UcsiOk errMask
    | UcsiErr e ->
        UcsiErr e

/// Best-effort recovery from a stuck-busy or timed-out command.
let private recoverBusy (state: UcsiState) : unit =
    state.RecoveryCount <- state.RecoveryCount + 1
    let _ = cancel state
    ()

/// Execute a standard UCSI command (never PPM_RESET, CANCEL, or ACK_CC_CI):
///   1. Wait bounded if CCI_BUSY is already asserted; attempt CANCEL recovery if stuck.
///   2. Write 64-bit CONTROL register.
///   3. Wait bounded for COMMAND_COMPLETE | ERROR | NOT_SUPPORTED.
///   4. Read MESSAGE_IN payload BEFORE ACK_CC_CI(false, true).
///   5. On CCI_ERROR: ACK_CC_CI(false, true) and read GET_ERROR_STATUS.
///   6. On timeout: CANCEL + ACK_CC_CI recovery and return UcsiErrTimeout.
let private execCommand (state: UcsiState) (ctrl: uint64) : UcsiResult<uint32 * byte[]> =
    let cmd = byte (ctrl &&& 0xFFUL)
    let readyRes =
        match waitNotBusy state with
        | UcsiOk _ -> UcsiOk ()
        | UcsiErr UcsiErrDeviceGone -> UcsiErr UcsiErrDeviceGone
        | UcsiErr _ ->
            // Stuck busy before issuing command: attempt CANCEL recovery once.
            state.TimeoutCount <- state.TimeoutCount + 1
            recoverBusy state
            match waitNotBusy state with
            | UcsiOk _ -> UcsiOk ()
            | UcsiErr e -> UcsiErr e
    match readyRes with
    | UcsiErr e -> UcsiErr e
    | UcsiOk () ->
        state.Bus.Write64 OFF_CONTROL ctrl
        let doneMask = CCI_COMMAND_COMPLETE ||| CCI_ERROR ||| CCI_NOT_SUPPORTED
        match waitCci state doneMask with
        | UcsiErr UcsiErrDeviceGone -> UcsiErr UcsiErrDeviceGone
        | UcsiErr _ ->
            state.TimeoutCount <- state.TimeoutCount + 1
            recoverBusy state
            UcsiErr (UcsiErrTimeout cmd)
        | UcsiOk cci ->
            if cciNotSupported cci then
                let _ = ackCcCi state false true
                state.ErrorCount <- state.ErrorCount + 1
                UcsiErr (UcsiErrNotSupported cmd)
            elif cciError cci then
                let _ = ackCcCi state false true
                state.ErrorCount <- state.ErrorCount + 1
                state.RecoveryCount <- state.RecoveryCount + 1
                match fetchErrorStatusRaw state with
                | UcsiOk errBits ->
                    state.LastError <- errBits
                    UcsiErr (UcsiErrCommand errBits)
                | UcsiErr _ ->
                    state.LastError <- ERR_UNDEFINED
                    UcsiErr (UcsiErrCommand ERR_UNDEFINED)
            else
                let len = cciDataLength cci
                let payload = if len > 0 then readMessageIn state len else [||]
                match ackCcCi state false true with
                | UcsiOk _ -> UcsiOk (cci, payload)
                | UcsiErr e -> UcsiErr e

// ============================================================================
// Standard UCSI command API
// ============================================================================

let private validConnector (state: UcsiState) (con: int) : bool =
    con >= 1 && con <= state.Ports.Length

let private getPort (state: UcsiState) (con: int) : UcsiPortState option =
    if validConnector state con then Some state.Ports.[con - 1] else None

let setNotificationEnable (state: UcsiState) (mask: uint16) : UcsiResult<unit> =
    match execCommand state (ctrlSetNotificationEnable mask) with
    | UcsiOk _ ->
        state.NotificationMask <- mask
        UcsiOk ()
    | UcsiErr e -> UcsiErr e

let getCapability (state: UcsiState) : UcsiResult<UcsiCapability> =
    match execCommand state (ctrlGetCapability ()) with
    | UcsiOk (_, payload) ->
        match decodeCapability payload with
        | UcsiOk cap ->
            state.Capabilities <- cap
            UcsiOk cap
        | UcsiErr e -> UcsiErr e
    | UcsiErr e -> UcsiErr e

let getConnectorCapability (state: UcsiState) (con: int) : UcsiResult<UcsiConnectorCapability> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    else
        match execCommand state (ctrlGetConnectorCapability con) with
        | UcsiOk (_, payload) ->
            match decodeConnectorCapability payload with
            | UcsiOk cap ->
                match getPort state con with
                | Some p ->
                    p.CapValid <- true
                    p.Capability <- cap
                | None -> ()
                UcsiOk cap
            | UcsiErr e -> UcsiErr e
        | UcsiErr e -> UcsiErr e

let getConnectorStatus (state: UcsiState) (con: int) : UcsiResult<UcsiConnectorStatus> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    else
        match execCommand state (ctrlGetConnectorStatus con) with
        | UcsiOk (_, payload) ->
            match decodeConnectorStatus payload with
            | UcsiOk st ->
                UcsiOk st
            | UcsiErr e -> UcsiErr e
        | UcsiErr e -> UcsiErr e

let connectorReset (state: UcsiState) (con: int) (isDataReset: bool) : UcsiResult<unit> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    elif isDataReset && state.Version < VERSION_2_0 then
        UcsiErr (UcsiErrNotSupported CMD_CONNECTOR_RESET)
    else
        match execCommand state (ctrlConnectorReset con isDataReset) with
        | UcsiOk _ -> UcsiOk ()
        | UcsiErr e -> UcsiErr e

/// Fetch a single page of 1..4 PDOs from offset.
let getPdos (state: UcsiState) (con: int) (isPartner: bool) (offset: int) (count: int) (isSource: bool) : UcsiResult<UcsiPdo[]> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    elif offset < 0 || offset > 255 || count < 1 || count > 4 then
        UcsiErr UcsiErrInvalidParams
    else
        match execCommand state (ctrlGetPdos con isPartner offset count isSource) with
        | UcsiOk (_, payload) ->
            let n = payload.Length / 4
            let out = Array.zeroCreate<UcsiPdo> n
            let mutable i = 0
            while i < n do
                out.[i] <- decodePdo (rdU32 payload (i * 4)) isSource
                i <- i + 1
            UcsiOk out
        | UcsiErr e -> UcsiErr e

/// Paginated GET_PDOS reader (bounded by maxPdos and MAX_PDO_PAGES).
let getAllPdos (state: UcsiState) (con: int) (isPartner: bool) (isSource: bool) (maxPdos: int) : UcsiResult<UcsiPdo[]> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    elif maxPdos <= 0 then
        UcsiOk [||]
    else
        let cap = if maxPdos > 32 then 32 else maxPdos
        let acc = Array.zeroCreate<UcsiPdo> cap
        let mutable total = 0
        let mutable page = 0
        let mutable more = true
        let mutable errOpt : UcsiError option = None
        while more && page < MAX_PDO_PAGES && total < cap do
            let remain = cap - total
            let req = if remain > 4 then 4 else remain
            match getPdos state con isPartner total req isSource with
            | UcsiErr e ->
                errOpt <- Some e
                more <- false
            | UcsiOk batch ->
                let mutable i = 0
                while i < batch.Length && total < cap do
                    acc.[total] <- batch.[i]
                    total <- total + 1
                    i <- i + 1
                if batch.Length < req then
                    more <- false
                page <- page + 1
        match errOpt with
        | Some e -> UcsiErr e
        | None ->
            let out = Array.zeroCreate<UcsiPdo> total
            let mutable i = 0
            while i < total do
                out.[i] <- acc.[i]
                i <- i + 1
            UcsiOk out

/// Fetch a single page of 1..2 alternate modes from offset.
let getAlternateModes (state: UcsiState) (recipient: byte) (con: int) (offset: int) (numModes: int) : UcsiResult<UcsiAltModeInfo[]> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    elif recipient > ALTMODE_RECIP_SOP_DOUBLE_PRIME || offset < 0 || offset > 255 || numModes < 1 || numModes > 2 then
        UcsiErr UcsiErrInvalidParams
    else
        match execCommand state (ctrlGetAlternateModes recipient con offset numModes) with
        | UcsiOk (_, payload) ->
            let n = payload.Length / 6
            let out = Array.zeroCreate<UcsiAltModeInfo> n
            let mutable i = 0
            while i < n do
                let baseOff = i * 6
                let svid = rdU16 payload baseOff
                let mid = rdU32 payload (baseOff + 2)
                out.[i] <-
                    { Svid = svid
                      Mid = mid
                      IsDisplayPort = (svid = SVID_DISPLAYPORT) }
                i <- i + 1
            UcsiOk out
        | UcsiErr e -> UcsiErr e

/// Paginated GET_ALTERNATE_MODES reader (bounded by maxModes and MAX_ALTMODE_PAGES).
let getAllAlternateModes (state: UcsiState) (recipient: byte) (con: int) (maxModes: int) : UcsiResult<UcsiAltModeInfo[]> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    elif recipient > ALTMODE_RECIP_SOP_DOUBLE_PRIME then
        UcsiErr UcsiErrInvalidParams
    elif maxModes <= 0 then
        UcsiOk [||]
    else
        let cap = if maxModes > 16 then 16 else maxModes
        let acc = Array.zeroCreate<UcsiAltModeInfo> cap
        let mutable total = 0
        let mutable page = 0
        let mutable more = true
        let mutable errOpt : UcsiError option = None
        while more && page < MAX_ALTMODE_PAGES && total < cap do
            let remain = cap - total
            let req = if remain > 2 then 2 else remain
            match getAlternateModes state recipient con total req with
            | UcsiErr e ->
                errOpt <- Some e
                more <- false
            | UcsiOk batch ->
                let mutable i = 0
                while i < batch.Length && total < cap do
                    acc.[total] <- batch.[i]
                    total <- total + 1
                    i <- i + 1
                if batch.Length < req then
                    more <- false
                page <- page + 1
        match errOpt with
        | Some e -> UcsiErr e
        | None ->
            let out = Array.zeroCreate<UcsiAltModeInfo> total
            let mutable i = 0
            while i < total do
                out.[i] <- acc.[i]
                i <- i + 1
            UcsiOk out

let getCamSupported (state: UcsiState) (con: int) : UcsiResult<byte> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    else
        match execCommand state (ctrlGetCamSupported con) with
        | UcsiOk (_, payload) ->
            let mask = if payload.Length >= 1 then payload.[0] else 0uy
            match getPort state con with
            | Some p -> p.CamSupportedMask <- mask
            | None -> ()
            UcsiOk mask
        | UcsiErr e -> UcsiErr e

let getCurrentCam (state: UcsiState) (con: int) : UcsiResult<int> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    else
        match execCommand state (ctrlGetCurrentCam con) with
        | UcsiOk (_, payload) ->
            let raw = if payload.Length >= 1 then payload.[0] else 0xFFuy
            let active = if raw = 0xFFuy then -1 else int raw
            match getPort state con with
            | Some p ->
                p.ActiveCam <- active
                match p.DpAltMode with
                | Some dp -> p.DpAltMode <- Some (decodeDpAltMode dp.CamIndex dp.Mid active)
                | None -> ()
            | None -> ()
            UcsiOk active
        | UcsiErr e -> UcsiErr e

let setNewCam (state: UcsiState) (con: int) (enter: bool) (camIdx: int) (amSpecific: uint32) : UcsiResult<unit> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    elif camIdx < 0 || camIdx > 254 then
        UcsiErr UcsiErrInvalidParams
    else
        match execCommand state (ctrlSetNewCam con enter camIdx amSpecific) with
        | UcsiOk _ ->
            match getPort state con with
            | Some p ->
                let nextActive = if enter then camIdx else if p.ActiveCam = camIdx then -1 else p.ActiveCam
                p.ActiveCam <- nextActive
                match p.DpAltMode with
                | Some dp -> p.DpAltMode <- Some (decodeDpAltMode dp.CamIndex dp.Mid nextActive)
                | None -> ()
            | None -> ()
            UcsiOk ()
        | UcsiErr e -> UcsiErr e

/// Enter DisplayPort Alt-Mode using the specified pin assignment mask (DP_PIN_C/D/E)
/// or full DisplayPort Configure VDO.
let enterDpAltMode (state: UcsiState) (con: int) (camIdx: int) (pinOrConfigVdo: uint32) : UcsiResult<unit> =
    setNewCam state con true camIdx pinOrConfigVdo

let exitAltMode (state: UcsiState) (con: int) (camIdx: int) : UcsiResult<unit> =
    setNewCam state con false camIdx 0u

let getCableProperty (state: UcsiState) (con: int) : UcsiResult<UcsiCableInfo option> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    else
        match execCommand state (ctrlGetCableProperty con) with
        | UcsiOk (_, payload) ->
            let info = decodeCableInfo payload
            match getPort state con with
            | Some p -> p.Cable <- info
            | None -> ()
            UcsiOk info
        | UcsiErr e -> UcsiErr e

let setDataRole (state: UcsiState) (con: int) (role: byte) : UcsiResult<unit> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    else
        match execCommand state (ctrlSetUor con role) with
        | UcsiOk _ -> UcsiOk ()
        | UcsiErr e -> UcsiErr e

let setDataMode (state: UcsiState) (con: int) (role: byte) : UcsiResult<unit> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    else
        match execCommand state (ctrlSetUom con role) with
        | UcsiOk _ -> UcsiOk ()
        | UcsiErr e -> UcsiErr e

let setPowerRole (state: UcsiState) (con: int) (role: byte) : UcsiResult<unit> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    else
        match execCommand state (ctrlSetPdr con role) with
        | UcsiOk _ -> UcsiOk ()
        | UcsiErr e -> UcsiErr e

let setPowerMode (state: UcsiState) (con: int) (role: byte) : UcsiResult<unit> =
    if con < 1 || con > MAX_CONNECTORS then
        UcsiErr (UcsiErrInvalidConnector con)
    else
        match execCommand state (ctrlSetPdm con role) with
        | UcsiOk _ -> UcsiOk ()
        | UcsiErr e -> UcsiErr e

// ============================================================================
// Port refresh, DisplayPort Alt-Mode discovery, IRQ & event loop
// ============================================================================

let private findDpAltMode (modes: UcsiAltModeInfo[]) (activeCam: int) : UcsiDpAltModeInfo option =
    let mutable found : UcsiDpAltModeInfo option = None
    let mutable i = 0
    while i < modes.Length do
        match found with
        | Some _ -> ()
        | None ->
            if modes.[i].Svid = SVID_DISPLAYPORT then
                found <- Some (decodeDpAltMode i modes.[i].Mid activeCam)
        i <- i + 1
    found

let private updateNegotiatedContract (p: UcsiPortState) : unit =
    if not p.Status.Connected || p.Status.Rdo = 0u then
        p.NegotiatedMv <- 0
        p.NegotiatedMa <- 0
    else
        let objPos = p.Status.RdoObjPos
        let srcPdos = if p.Status.IsProvider then p.LocalSourcePdos else p.PartnerSourcePdos
        if objPos >= 1 && objPos <= srcPdos.Length then
            let pdo = srcPdos.[objPos - 1]
            p.NegotiatedMv <- pdo.VoltageMv
            p.NegotiatedMa <- if p.Status.RdoOpCurrentMa > 0 then p.Status.RdoOpCurrentMa else pdo.CurrentMa
        else
            p.NegotiatedMv <- 0
            p.NegotiatedMa <- p.Status.RdoOpCurrentMa

let private clearPartnerState (p: UcsiPortState) : unit =
    p.PartnerSourcePdos <- [||]
    p.PartnerSinkPdos <- [||]
    p.PartnerAltModes <- [||]
    p.Cable <- None
    p.ActiveCam <- -1
    p.NegotiatedMv <- 0
    p.NegotiatedMa <- 0
    match p.DpAltMode with
    | Some dp -> p.DpAltMode <- Some (decodeDpAltMode dp.CamIndex dp.Mid -1)
    | None -> ()

/// Refresh full state (status, PDOs, alternate modes, DP Alt-Mode, cable) for a port.
/// Returns the first non-fatal refresh error (if any) without aborting remaining updates.
let refreshPort (state: UcsiState) (con: int) : UcsiResult<UcsiConnectorStatus * uint16 * UcsiError option> =
    match getPort state con with
    | None -> UcsiErr (UcsiErrInvalidConnector con)
    | Some p ->
        match getConnectorStatus state con with
        | UcsiErr e -> UcsiErr e
        | UcsiOk st ->
            p.StatusValid <- true
            p.Status <- st
            let mutable firstErr : UcsiError option = None
            let mutable portErr = ERR_NONE
            let recordErr e =
                match firstErr with
                | None -> firstErr <- Some e
                | Some _ -> ()

            if (st.StatusChange &&& NTFY_ERROR) <> 0us then
                match fetchErrorStatusRaw state with
                | UcsiOk errBits ->
                    portErr <- errBits
                    p.LastError <- errBits
                    state.LastError <- errBits
                    if errBits <> ERR_NONE then
                        state.ErrorCount <- state.ErrorCount + 1
                | UcsiErr e -> recordErr e

            // Local source/sink PDOs (refresh when empty or on power capability/reset change)
            if p.LocalSourcePdos.Length = 0 then
                match getAllPdos state con false true 8 with
                | UcsiOk pdos -> p.LocalSourcePdos <- pdos
                | UcsiErr e -> recordErr e
            if p.LocalSinkPdos.Length = 0 then
                match getAllPdos state con false false 8 with
                | UcsiOk pdos -> p.LocalSinkPdos <- pdos
                | UcsiErr e -> recordErr e

            // Local connector alt-modes (for CAM index mapping)
            if p.LocalAltModes.Length = 0 then
                match getAllAlternateModes state ALTMODE_RECIP_CONNECTOR con 8 with
                | UcsiOk modes -> p.LocalAltModes <- modes
                | UcsiErr e -> recordErr e
                match getCamSupported state con with
                | UcsiOk _ -> ()
                | UcsiErr e -> recordErr e

            if not st.Connected then
                clearPartnerState p
                // Preserve local DP Alt-Mode descriptor (marked inactive) if connector supports DP.
                p.DpAltMode <- findDpAltMode p.LocalAltModes -1
            else
                // Partner source & sink PDOs
                match getAllPdos state con true true 8 with
                | UcsiOk pdos -> p.PartnerSourcePdos <- pdos
                | UcsiErr e -> recordErr e
                match getAllPdos state con true false 8 with
                | UcsiOk pdos -> p.PartnerSinkPdos <- pdos
                | UcsiErr e -> recordErr e

                // Cable property
                match getCableProperty state con with
                | UcsiOk _ -> ()
                | UcsiErr e -> recordErr e

                // Alternate modes & DisplayPort Alt-Mode discovery (SVID 0xFF01)
                if st.PartnerAltMode then
                    match getAllAlternateModes state ALTMODE_RECIP_SOP con 8 with
                    | UcsiOk modes -> p.PartnerAltModes <- modes
                    | UcsiErr e -> recordErr e
                else
                    p.PartnerAltModes <- [||]

                match getCurrentCam state con with
                | UcsiOk _ -> ()
                | UcsiErr e -> recordErr e

                // Map DP Alt-Mode onto the connector's CAM index when present in partner or local list.
                let partnerHasDp =
                    match findDpAltMode p.PartnerAltModes p.ActiveCam with
                    | Some _ -> true
                    | None -> false
                let localDp = findDpAltMode p.LocalAltModes p.ActiveCam
                if partnerHasDp then
                    match localDp with
                    | Some dp -> p.DpAltMode <- Some dp
                    | None -> p.DpAltMode <- findDpAltMode p.PartnerAltModes p.ActiveCam
                else
                    p.DpAltMode <- None

                updateNegotiatedContract p

            UcsiOk (st, portErr, firstErr)

/// Initialize UCSI controller:
///   1. Read VERSION and select v1.2 (16B) vs v2.0 (256B) mailbox layout.
///   2. Execute PPM_RESET.
///   3. Enable notifications via SET_NOTIFICATION_ENABLE.
///   4. Query GET_CAPABILITY and allocate port state array.
///   5. Query GET_CONNECTOR_CAPABILITY and initial status/PDOs/alt-modes per port.
let init (state: UcsiState) (notificationMask: uint16) : UcsiResult<UcsiCapability> =
    let ver = readVersion state
    if ver = 0xFFFFus then
        UcsiErr UcsiErrDeviceGone
    elif ver < 0x0100us then
        UcsiErr (UcsiErrInvalidVersion ver)
    else
        state.Version <- ver
        if ver >= VERSION_2_0 then
            state.MessageLen <- MESSAGE_LEN_V2
            state.OffMessageOut <- OFF_MESSAGE_OUT_V2
        else
            state.MessageLen <- MESSAGE_LEN_V1
            state.OffMessageOut <- OFF_MESSAGE_OUT_V1

        match ppmReset state with
        | UcsiErr e -> UcsiErr e
        | UcsiOk _ ->
            match setNotificationEnable state notificationMask with
            | UcsiErr e -> UcsiErr e
            | UcsiOk () ->
                match getCapability state with
                | UcsiErr e -> UcsiErr e
                | UcsiOk cap ->
                    if cap.NumConnectors < 1 || cap.NumConnectors > MAX_CONNECTORS then
                        UcsiErr (UcsiErrInvalidConnector cap.NumConnectors)
                    else
                        let ports = Array.zeroCreate<UcsiPortState> cap.NumConnectors
                        let mutable i = 0
                        while i < cap.NumConnectors do
                            ports.[i] <- makePortState (i + 1)
                            i <- i + 1
                        state.Ports <- ports

                        let mutable initErr : UcsiError option = None
                        let mutable con = 1
                        while con <= cap.NumConnectors do
                            match getConnectorCapability state con with
                            | UcsiOk _ -> ()
                            | UcsiErr e ->
                                match initErr with
                                | None -> initErr <- Some e
                                | Some _ -> ()
                            match refreshPort state con with
                            | UcsiOk _ -> ()
                            | UcsiErr e ->
                                match initErr with
                                | None -> initErr <- Some e
                                | Some _ -> ()
                            con <- con + 1

                        match initErr with
                        | Some e -> UcsiErr e
                        | None ->
                            state.Initialized <- true
                            UcsiOk cap

/// IRQ-safe notification latch: performs no mailbox command I/O.
let onIrq (state: UcsiState) : unit =
    state.IrqCount <- state.IrqCount + 1
    state.IrqPending <- true

/// Poll CCI once, service any pending connector-change event, refresh port state
/// (status, PDOs, DP Alt-Mode, errors), and finish with ACK_CC_CI(ackCi=true).
let pollConnectorChange (state: UcsiState) : UcsiResult<UcsiConnectorEvent option> =
    if not state.Initialized then
        UcsiErr UcsiErrNotInitialized
    else
        state.IrqPending <- false
        let mutable cci = readCci state
        if cci = 0xFFFFFFFFu then
            UcsiErr UcsiErrDeviceGone
        else
            // Handle any stray busy/error/completion state before reading connector change.
            if cciBusy cci then
                match waitNotBusy state with
                | UcsiOk nextCci -> cci <- nextCci
                | UcsiErr _ ->
                    state.TimeoutCount <- state.TimeoutCount + 1
                    recoverBusy state
                    cci <- readCci state
            if cci = 0xFFFFFFFFu then
                UcsiErr UcsiErrDeviceGone
            else
                if cciError cci then
                    let _ = ackCcCi state false true
                    state.ErrorCount <- state.ErrorCount + 1
                    state.RecoveryCount <- state.RecoveryCount + 1
                    match fetchErrorStatusRaw state with
                    | UcsiOk errBits -> state.LastError <- errBits
                    | UcsiErr _ -> state.LastError <- ERR_UNDEFINED
                    cci <- readCci state
                elif cciCommandComplete cci then
                    let _ = ackCcCi state false true
                    cci <- readCci state

                let con = cciConnector cci
                if con = 0 then
                    UcsiOk None
                elif not (validConnector state con) then
                    // Acknowledge stray invalid connector index so controller cannot wedge.
                    let _ = ackCcCi state true false
                    state.ErrorCount <- state.ErrorCount + 1
                    UcsiErr (UcsiErrInvalidConnector con)
                else
                    let p = state.Ports.[con - 1]
                    // A transient CC communication error (e.g. after a partner hard reset) must not
                    // let the ACK below consume the change with stale cached status: retry the
                    // read-only refresh exactly once. No other error is retried.
                    let refreshRes =
                        match refreshPort state con with
                        | UcsiErr (UcsiErrCommand errBits) when errBits = ERR_CC_COMM_ERROR ->
                            refreshPort state con
                        | res -> res
                    // Always ACK connector change so future queued events can surface,
                    // even if a sub-command failed mid-disconnect.
                    let ackRes = ackCcCi state true false
                    match refreshRes with
                    | UcsiErr e ->
                        match ackRes with
                        | UcsiErr _ -> state.RecoveryCount <- state.RecoveryCount + 1
                        | UcsiOk _ -> ()
                        UcsiErr e
                    | UcsiOk (st, portErr, firstErr) ->
                        p.EventCount <- p.EventCount + 1
                        state.EventCount <- state.EventCount + 1
                        let chg = st.StatusChange
                        let hasDp =
                            match p.DpAltMode with
                            | Some _ -> st.Connected
                            | None -> false
                        let ev =
                            { Connector = con
                              StatusChange = chg
                              Connected = st.Connected
                              ConnectChanged = (chg &&& NTFY_CONNECT_CHANGE) <> 0us
                              PowerRoleChanged = (chg &&& NTFY_POWER_DIR_CHANGE) <> 0us
                              PowerLevelChanged = (chg &&& NTFY_PWR_LEVEL_CHANGE) <> 0us
                              PowerOpModeChanged = (chg &&& NTFY_PWR_OPMODE_CHANGE) <> 0us
                              PartnerChanged = (chg &&& NTFY_PARTNER_CHANGE) <> 0us
                              CamChanged = (chg &&& NTFY_CAM_CHANGE) <> 0us
                              PdResetComplete = (chg &&& NTFY_PD_RESET_COMPLETE) <> 0us
                              Attention = (chg &&& NTFY_ATTENTION) <> 0us
                              ErrorFlagged = (chg &&& NTFY_ERROR) <> 0us
                              ErrorStatus = portErr
                              RefreshError = firstErr
                              HasDisplayPort = hasDp
                              NegotiatedMv = p.NegotiatedMv
                              NegotiatedMa = p.NegotiatedMa }
                        match ackRes with
                        | UcsiOk _ -> UcsiOk (Some ev)
                        | UcsiErr e -> UcsiErr e

/// Drain up to maxEvents queued connector-change events (bounded, never infinite).
let drainEvents (state: UcsiState) (maxEvents: int) : UcsiResult<UcsiConnectorEvent[]> =
    if not state.Initialized then
        UcsiErr UcsiErrNotInitialized
    elif maxEvents <= 0 then
        UcsiOk [||]
    else
        let hardCap =
            let scaled = state.Ports.Length * 8
            let minCap = if scaled < 8 then 8 else scaled
            if maxEvents > minCap then minCap else maxEvents
        let acc = Array.zeroCreate<UcsiConnectorEvent> hardCap
        let mutable count = 0
        let mutable more = true
        let mutable errOpt : UcsiError option = None
        while more && count < hardCap do
            match pollConnectorChange state with
            | UcsiOk (Some ev) ->
                acc.[count] <- ev
                count <- count + 1
            | UcsiOk None ->
                more <- false
            | UcsiErr e ->
                errOpt <- Some e
                more <- false
        match errOpt with
        | Some e -> UcsiErr e
        | None ->
            let out = Array.zeroCreate<UcsiConnectorEvent> count
            let mutable i = 0
            while i < count do
                out.[i] <- acc.[i]
                i <- i + 1
            UcsiOk out

// ============================================================================
// Capability-oriented snapshot & control API
// ============================================================================

let fullCap : UcsiCap =
    { CanRead = true
      CanControl = true
      CanReset = true
      Revoked = false
      AllPorts = true
      PortMask = 0xFFFFFFFFu }

let readOnlyCap : UcsiCap =
    { CanRead = true
      CanControl = false
      CanReset = false
      Revoked = false
      AllPorts = true
      PortMask = 0xFFFFFFFFu }

let unprivilegedCap : UcsiCap =
    { CanRead = false
      CanControl = false
      CanReset = false
      Revoked = false
      AllPorts = false
      PortMask = 0u }

let forPortCap (con: int) (canControl: bool) (canReset: bool) : UcsiCap =
    if con >= 1 && con <= 32 then
        { CanRead = true
          CanControl = canControl
          CanReset = canReset
          Revoked = false
          AllPorts = false
          PortMask = 1u <<< (con - 1) }
    else
        unprivilegedCap

let revokeCap (cap: UcsiCap) : UcsiCap =
    { CanRead = cap.CanRead
      CanControl = cap.CanControl
      CanReset = cap.CanReset
      Revoked = true
      AllPorts = cap.AllPorts
      PortMask = cap.PortMask }

let attenuateCap (cap: UcsiCap) (canControl: bool) (canReset: bool) (portMask: uint32) : UcsiCap =
    { CanRead = cap.CanRead
      CanControl = cap.CanControl && canControl
      CanReset = cap.CanReset && canReset
      Revoked = cap.Revoked
      AllPorts = false
      PortMask = if cap.AllPorts then portMask else (cap.PortMask &&& portMask) }

let private capAllowsPort (cap: UcsiCap) (con: int) : bool =
    if cap.AllPorts then true
    elif con >= 1 && con <= 32 then (cap.PortMask &&& (1u <<< (con - 1))) <> 0u
    else false

let private checkRead (cap: UcsiCap) : UcsiResult<unit> =
    if cap.Revoked then UcsiErr UcsiErrCapRevoked
    elif not cap.CanRead then UcsiErr UcsiErrCapDenied
    else UcsiOk ()

let private checkPortRead (cap: UcsiCap) (con: int) : UcsiResult<unit> =
    if cap.Revoked then UcsiErr UcsiErrCapRevoked
    elif not cap.CanRead || not (capAllowsPort cap con) then UcsiErr UcsiErrCapDenied
    else UcsiOk ()

let private checkPortControl (cap: UcsiCap) (con: int) : UcsiResult<unit> =
    if cap.Revoked then UcsiErr UcsiErrCapRevoked
    elif not cap.CanControl || not (capAllowsPort cap con) then UcsiErr UcsiErrCapDenied
    else UcsiOk ()

let private checkPortReset (cap: UcsiCap) (con: int) : UcsiResult<unit> =
    if cap.Revoked then UcsiErr UcsiErrCapRevoked
    elif not cap.CanReset || not (capAllowsPort cap con) then UcsiErr UcsiErrCapDenied
    else UcsiOk ()

let private snapshotPort (p: UcsiPortState) : UcsiPortSnapshot =
    let hasDp =
        match p.DpAltMode with
        | Some _ -> p.Status.Connected
        | None -> false
    { Index = p.Index
      CapValid = p.CapValid
      Capability = p.Capability
      StatusValid = p.StatusValid
      Status = p.Status
      NegotiatedMv = p.NegotiatedMv
      NegotiatedMa = p.NegotiatedMa
      LocalSourcePdos = copyPdos p.LocalSourcePdos
      LocalSinkPdos = copyPdos p.LocalSinkPdos
      PartnerSourcePdos = copyPdos p.PartnerSourcePdos
      PartnerSinkPdos = copyPdos p.PartnerSinkPdos
      LocalAltModes = copyAltModes p.LocalAltModes
      PartnerAltModes = copyAltModes p.PartnerAltModes
      CamSupportedMask = p.CamSupportedMask
      ActiveCam = p.ActiveCam
      HasDisplayPort = hasDp
      DpAltMode = p.DpAltMode
      Cable = p.Cable
      LastError = p.LastError
      EventCount = p.EventCount }

let getSnapshot (cap: UcsiCap) (state: UcsiState) : UcsiResult<UcsiSnapshot> =
    match checkRead cap with
    | UcsiErr e -> UcsiErr e
    | UcsiOk () ->
        if not cap.AllPorts then
            UcsiErr UcsiErrCapDenied
        else
            let ports = Array.zeroCreate<UcsiPortSnapshot> state.Ports.Length
            let mutable i = 0
            while i < state.Ports.Length do
                ports.[i] <- snapshotPort state.Ports.[i]
                i <- i + 1
            UcsiOk
                { Version = state.Version
                  ConnectorCount = state.Ports.Length
                  Initialized = state.Initialized
                  NotificationMask = state.NotificationMask
                  Capabilities = state.Capabilities
                  Ports = ports
                  IrqCount = state.IrqCount
                  EventCount = state.EventCount
                  ErrorCount = state.ErrorCount
                  TimeoutCount = state.TimeoutCount
                  RecoveryCount = state.RecoveryCount
                  LastError = state.LastError }

let getPortSnapshot (cap: UcsiCap) (state: UcsiState) (con: int) : UcsiResult<UcsiPortSnapshot> =
    match checkPortRead cap con with
    | UcsiErr e -> UcsiErr e
    | UcsiOk () ->
        match getPort state con with
        | None -> UcsiErr (UcsiErrInvalidConnector con)
        | Some p -> UcsiOk (snapshotPort p)

let getPowerDeliveryStatus (cap: UcsiCap) (state: UcsiState) (con: int) : UcsiResult<UcsiPowerStatus> =
    match getPortSnapshot cap state con with
    | UcsiErr e -> UcsiErr e
    | UcsiOk p ->
        UcsiOk
            { Connector = p.Index
              Connected = p.Status.Connected
              IsProvider = p.Status.IsProvider
              PowerOpMode = p.Status.PowerOpMode
              NegotiatedMv = p.NegotiatedMv
              NegotiatedMa = p.NegotiatedMa
              Rdo = p.Status.Rdo
              SinkPathEnabled = p.Status.SinkPathEnabled
              PartnerSourcePdos = p.PartnerSourcePdos
              PartnerSinkPdos = p.PartnerSinkPdos }

let getDisplayPortStatus (cap: UcsiCap) (state: UcsiState) (con: int) : UcsiResult<UcsiDisplayPortStatus> =
    match getPortSnapshot cap state con with
    | UcsiErr e -> UcsiErr e
    | UcsiOk p ->
        UcsiOk
            { Connector = p.Index
              Connected = p.Status.Connected
              PartnerSupportsAltMode = p.Status.PartnerAltMode
              HasDisplayPort = p.HasDisplayPort
              ActiveCam = p.ActiveCam
              DpAltMode = p.DpAltMode
              OrientationReversed = p.Status.OrientationReversed }

let capResetConnector (cap: UcsiCap) (state: UcsiState) (con: int) (isDataReset: bool) : UcsiResult<unit> =
    match checkPortReset cap con with
    | UcsiErr e -> UcsiErr e
    | UcsiOk () -> connectorReset state con isDataReset

let capPpmReset (cap: UcsiCap) (state: UcsiState) : UcsiResult<unit> =
    if cap.Revoked then UcsiErr UcsiErrCapRevoked
    elif not cap.CanReset || not cap.AllPorts then UcsiErr UcsiErrCapDenied
    else
        match ppmReset state with
        | UcsiOk _ -> UcsiOk ()
        | UcsiErr e -> UcsiErr e

let capCancel (cap: UcsiCap) (state: UcsiState) : UcsiResult<unit> =
    if cap.Revoked then UcsiErr UcsiErrCapRevoked
    elif not cap.CanReset then UcsiErr UcsiErrCapDenied
    else
        match cancel state with
        | UcsiOk _ -> UcsiOk ()
        | UcsiErr e -> UcsiErr e

let capEnterDpAltMode (cap: UcsiCap) (state: UcsiState) (con: int) (camIdx: int) (pinOrConfigVdo: uint32) : UcsiResult<unit> =
    match checkPortControl cap con with
    | UcsiErr e -> UcsiErr e
    | UcsiOk () -> enterDpAltMode state con camIdx pinOrConfigVdo

let capExitAltMode (cap: UcsiCap) (state: UcsiState) (con: int) (camIdx: int) : UcsiResult<unit> =
    match checkPortControl cap con with
    | UcsiErr e -> UcsiErr e
    | UcsiOk () -> exitAltMode state con camIdx

let capSetDataRole (cap: UcsiCap) (state: UcsiState) (con: int) (role: byte) : UcsiResult<unit> =
    match checkPortControl cap con with
    | UcsiErr e -> UcsiErr e
    | UcsiOk () -> setDataRole state con role

let capSetPowerRole (cap: UcsiCap) (state: UcsiState) (con: int) (role: byte) : UcsiResult<unit> =
    match checkPortControl cap con with
    | UcsiErr e -> UcsiErr e
    | UcsiOk () -> setPowerRole state con role

#if HOST_TEST
/// Construct a UcsiBus from host-test MMIO callbacks (e.g. FakeUcsi.UcsiController).
let createHostBus
    (readByte: int -> byte)
    (writeByte: int -> byte -> unit)
    (read16: int -> uint16)
    (read32: int -> uint32)
    (read64: int -> uint64)
    (write64: int -> uint64 -> unit)
    (relax: unit -> unit) : UcsiBus =
    { ReadByte = readByte
      WriteByte = writeByte
      Read16 = read16
      Read32 = read32
      Read64 = read64
      Write64 = write64
      Relax = relax }
#endif
