module UsbR8152

// ============================================================================
// Pure-F# Realtek RTL8152 / RTL8153 / RTL8156 USB-C Ethernet driver core.
//
// Spec / hardware basis: Realtek r8152 register map & descriptor format
// (RTL8152B 100M, RTL8153/8153B/8153C 1G, RTL8156/8156B 2.5G).
//
// Purity & kernel-compatibility invariants:
//   - ZERO module-level mutable state and ZERO module-level reference values
//     or arrays; all mutable state lives inside R8152State records created by
//     createState.
//   - ZERO BCL calls beyond System.String(char[]) and plain arrays.
//   - Compiles identically under `dotnet fsi --define:HOST_TEST` and
//     `rbtc --kernel`.
//   - Fail-closed validation for chip versions, vendor control transfers,
//     byte-enable masks, MAC addresses, MTU/RMS bounds, PHY status decoding,
//     and TX/RX bulk descriptor alignment, lengths, CRC, and checksum flags.
// ============================================================================

// ============================================================================
// USB IDs & vendor control transfer constants
// ============================================================================

let VENDOR_REALTEK = 0x0BDAus
let PID_RTL8152 = 0x8152us
let PID_RTL8153 = 0x8153us
let PID_RTL8156 = 0x8156us

// USB setup bmRequestType values (Device-level vendor requests)
let USB_REQ_TYPE_VENDOR_DEV_OUT = 0x40uy
let USB_REQ_TYPE_VENDOR_DEV_IN = 0xC0uy

// Realtek vendor control requests (both read and write use bRequest = 0x05)
let RTL8152_REQ_GET_REGS = 0x05uy
let RTL8152_REQ_SET_REGS = 0x05uy

// wIndex upper byte: target MCU address space
let MCU_TYPE_USB = 0x0000us
let MCU_TYPE_PLA = 0x0100us

// wIndex lower byte: start (bits 3:0) and end (bits 7:4) byte-enable masks
let BYTE_EN_START_MASK = 0x0Fuy
let BYTE_EN_END_MASK = 0xF0uy
let BYTE_EN_BYTE = 0x11uy
let BYTE_EN_WORD = 0x33uy
let BYTE_EN_DWORD = 0xFFuy
let BYTE_EN_SIX_BYTES = 0x3Fuy

// ============================================================================
// PLA & USB register offsets
// ============================================================================

// PLA registers (MCU_TYPE_PLA = 0x0100)
let PLA_IDR = 0xC000us          // 6-byte MAC address
let PLA_RCR = 0xC010us          // 4-byte RX filter configuration
let PLA_RMS = 0xC016us          // 2-byte RX maximum packet size
let PLA_MAR = 0xCD00us          // 8-byte multicast hash filter
let PLA_BACKUP = 0xD000us
let PLA_BDC_CR = 0xD1A0us
let PLA_TEREDO_CFG = 0xD282us
let PLA_TCR0 = 0xE610us         // 4-byte TX config 0 (chip version in [31:16])
let PLA_TCR1 = 0xE612us         // 2-byte TX config 1
let PLA_MTPS = 0xE615us         // 1-byte max TX packet size
let PLA_CR = 0xE813us           // 1-byte command register
let PLA_CRWECR = 0xE81Cus       // 1-byte config register write enable
let PLA_RX_FIFO_FULL = 0xE81Eus
let PLA_OOB_CTRL = 0xE84Cus
let PLA_PHYSTATUS = 0xE908us    // 2-byte PHY link/speed/duplex status

// USB registers (MCU_TYPE_USB = 0x0000)
let USB_USB2PHY = 0xB41Eus
let USB_SSPHYLINK2 = 0xB428us
let USB_U2P3_CTRL = 0xB460us
let USB_CSR_DUMMY1 = 0xB464us
let USB_CSR_DUMMY2 = 0xB466us
let USB_DEV_STAT = 0xB808us
let USB_CONNECT_TIMER = 0xBF88us
let USB_RX_EARLY_TIMEOUT = 0xD42Cus
let USB_RX_EARLY_SIZE = 0xD42Eus
let USB_POWER_CUT = 0xD80Aus
let USB_MISC_0 = 0xD81Aus
let USB_AFE_CTRL2 = 0xD824us

// PLA_TCR0 upper 16-bit chip version mask and IDs
let VERSION_MASK = 0x7CF0u
let RTL_VER_01 = 0x4C00u        // RTL8152B rev 1
let RTL_VER_02 = 0x4C10u        // RTL8152B rev 2
let RTL_VER_03 = 0x5C00u        // RTL8153 rev 1
let RTL_VER_04 = 0x5C10u        // RTL8153 rev 2
let RTL_VER_05 = 0x5C20u        // RTL8153 rev 3
let RTL_VER_06 = 0x5C30u        // RTL8153 rev 4
let RTL_VER_07 = 0x4800u        // RTL8152B rev 3
let RTL_VER_08 = 0x6000u        // RTL8153B rev 1
let RTL_VER_09 = 0x6010u        // RTL8153B rev 2
let RTL_VER_10 = 0x7020u        // RTL8156 rev 1
let RTL_VER_11 = 0x7030u        // RTL8156 rev 2
let RTL_VER_12 = 0x7400u        // RTL8156B rev 1
let RTL_VER_13 = 0x7410u        // RTL8156B rev 2
let RTL_VER_14 = 0x6400u        // RTL8153C
let RTL_VER_15 = 0x7420u        // RTL8156B rev 3

// PLA_CR bits
let CR_RST = 0x10uy
let CR_RE = 0x08uy
let CR_TE = 0x04uy
let CR_VALID_MASK = 0x1Cuy

// PLA_CRWECR values
let CRWECR_NORMAL = 0x00uy
let CRWECR_CONFIG = 0xC0uy

// PLA_RCR bits
let RCR_AAP = 0x00000001u       // Accept all physical (promiscuous)
let RCR_APM = 0x00000002u       // Accept physical match (unicast)
let RCR_AM = 0x00000004u        // Accept multicast
let RCR_AB = 0x00000008u        // Accept broadcast
let RCR_ACPT_ALL = 0x0000000Fu
let RCR_ACPT_FLOW = 0x00000080u
let RCR_VALID_MASK = 0x0000008Fu

// PLA_PHYSTATUS bits (matches Realtek RTL8152/8153/8156/8125 layout)
let PHYSTATUS_FULL_DUP = 0x0001us
let PHYSTATUS_LINK = 0x0002us
let PHYSTATUS_10M = 0x0004us
let PHYSTATUS_100M = 0x0008us
let PHYSTATUS_1000M = 0x0010us
let PHYSTATUS_RX_FLOW = 0x0020us
let PHYSTATUS_TX_FLOW = 0x0040us
let PHYSTATUS_2500M = 0x0400us
let PHYSTATUS_SPEED_MASK = 0x041Cus

// ============================================================================
// Descriptor & Ethernet framing constants
// ============================================================================

let TX_DESC_LEN = 8
let RX_DESC_LEN = 24
let TX_ALIGN = 4
let RX_ALIGN = 8

let ETH_HDR_LEN = 14
let ETH_VLAN_LEN = 4
let ETH_FCS_LEN = 4
let MIN_MTU = 68
let DEFAULT_MTU = 1500
let MAX_MTU_8152B = 1500
let MAX_MTU_8153 = 9216
let MAX_MTU_8156 = 9216

let MAX_TX_AGG_8152B = 4
let MAX_RX_AGG_8152B = 10
let MAX_TX_AGG_8153 = 16
let MAX_RX_AGG_8153 = 32
let MAX_TX_AGG_8156 = 32
let MAX_RX_AGG_8156 = 64

// Maximum single vendor register transfer size supported by this core
let MAX_REG_TRANSFER_LEN = 64

// TX descriptor opts1 bits
let TX_FS = 0x80000000u
let TX_LS = 0x40000000u
let TX_LGSEND = 0x20000000u
let TX_GTSENDV4 = 0x10000000u
let TX_GTSENDV6 = 0x08000000u
let TX_GTTCPHO_SHIFT = 18
let TX_GTTCPHO_MASK = 0x7Fu
let TX_LEN_MASK = 0x0003FFFFu

// TX descriptor opts2 bits
let TX_UDP_CS = 0x80000000u
let TX_TCP_CS = 0x40000000u
let TX_IPV4_CS = 0x20000000u
let TX_IPV6_CS = 0x10000000u
let TX_TCPHO_SHIFT = 17
let TX_TCPHO_MAX = 0x7FF
let TX_TCPHO_MASK = 0x7FFu
let TX_VLAN_TAG = 0x00010000u
let TX_VLAN_MASK = 0x0000FFFFu

// RX descriptor opts1 bits
let RX_LEN_MASK = 0x00007FFFu
let RX_CRC_ERR = 0x00008000u

// RX descriptor opts2 bits (protocol checksum performed / matched)
let RX_UDP_CS = 0x00800000u
let RX_TCP_CS = 0x00400000u
let RX_IPV4_CS = 0x00200000u
let RX_IPV6_CS = 0x00100000u

// RX descriptor opts3 bits (checksum failures & VLAN tag)
let RX_IPF = 0x00800000u
let RX_UDPF = 0x00400000u
let RX_TCPF = 0x00200000u
let RX_VLAN_TAG = 0x00010000u
let RX_VLAN_MASK = 0x0000FFFFu

// ============================================================================
// Result, error, and protocol types
// ============================================================================

type R8152Error =
    | ErrBufferTooShort
    | ErrUnknownChipVersion
    | ErrInvalidMcuType
    | ErrBadByteEnable
    | ErrMisalignedAddress
    | ErrInvalidLength
    | ErrInvalidMac
    | ErrInvalidFilter
    | ErrInvalidMtu
    | ErrInvalidLinkSpeed
    | ErrBadTxDesc
    | ErrBadRxDesc
    | ErrMisalignedFrame
    | ErrFrameTooShort
    | ErrFrameTooLarge
    | ErrRxCrcError
    | ErrNoFrames
    | ErrTooManyFrames
    | ErrLinkDown
    | ErrNotEnabled
    | ErrInvalidState

type R8152Result<'T> =
    | R8152Ok of 'T
    | R8152Err of R8152Error

type ChipFamily =
    | ChipRtl8152B
    | ChipRtl8153
    | ChipRtl8153B
    | ChipRtl8153C
    | ChipRtl8156
    | ChipRtl8156B

type ChipInfo =
    { Family: ChipFamily
      RawVersion: uint32
      Revision: int
      MaxSpeedMbps: int
      MaxMtu: int
      MaxTxAgg: int
      MaxRxAgg: int }

type UsbSetupPacket =
    { RequestType: byte
      Request: byte
      Value: uint16
      Index: uint16
      Length: uint16 }

type RegTransfer =
    { Setup: UsbSetupPacket
      Data: byte[]
      LogicalLength: int
      OffsetInDword: int }

type RxFilter =
    { Promiscuous: bool
      Unicast: bool
      Multicast: bool
      Broadcast: bool
      FlowControl: bool }

type LinkStatus =
    { LinkUp: bool
      SpeedMbps: int
      FullDuplex: bool
      RxFlowControl: bool
      TxFlowControl: bool }

type TxOffload =
    { FirstSeg: bool
      LastSeg: bool
      Ipv4Csum: bool
      Ipv6Csum: bool
      TcpCsum: bool
      UdpCsum: bool
      TcpHdrOffset: int
      VlanTag: uint16 option }

type TxDesc =
    { Length: int
      Opts1: uint32
      Opts2: uint32
      Offload: TxOffload }

type RxCsumStatus =
    { Ipv4Ok: bool
      Ipv6Ok: bool
      TcpOk: bool
      UdpOk: bool
      IpFail: bool
      TcpFail: bool
      UdpFail: bool }

type RxDesc =
    { PacketLength: int
      CrcError: bool
      Csum: RxCsumStatus
      VlanTag: uint16 option
      Opts1: uint32
      Opts2: uint32
      Opts3: uint32 }

type RxFrameInput =
    { Frame: byte[]
      CrcError: bool
      Csum: RxCsumStatus
      VlanTag: uint16 option }

type DecodedTxFrame =
    { Desc: TxDesc
      Frame: byte[] }

type DecodedRxFrame =
    { Desc: RxDesc
      Frame: byte[]
      FrameHasFcs: bool }

type R8152Stats =
    { mutable RxFrames: int64
      mutable TxFrames: int64
      mutable RxBytes: int64
      mutable TxBytes: int64
      mutable RxDrops: int64
      mutable TxDrops: int64
      mutable RxBatches: int64
      mutable TxBatches: int64
      mutable MalformedDescs: int64
      mutable CrcErrors: int64
      mutable CsumErrors: int64
      mutable VlanTaggedRx: int64
      mutable VlanTaggedTx: int64
      mutable LinkFlaps: int64
      mutable Resets: int64 }

type R8152State =
    { Chip: ChipInfo
      MacAddress: byte[]
      mutable EnabledRx: bool
      mutable EnabledTx: bool
      mutable Mtu: int
      mutable Rms: int
      mutable RxFilterMask: uint32
      mutable Link: LinkStatus
      mutable ResetPending: bool
      Stats: R8152Stats }

// ============================================================================
// Pure little-endian codecs & helpers
// ============================================================================

let private readU16Le (buf: byte[]) (off: int) : uint16 =
    let b0 = uint16 (int buf.[off] &&& 0xFF)
    let b1 = uint16 (int buf.[off + 1] &&& 0xFF)
    b0 ||| (b1 <<< 8)

let private readU32Le (buf: byte[]) (off: int) : uint32 =
    let b0 = uint32 (int buf.[off] &&& 0xFF)
    let b1 = uint32 (int buf.[off + 1] &&& 0xFF)
    let b2 = uint32 (int buf.[off + 2] &&& 0xFF)
    let b3 = uint32 (int buf.[off + 3] &&& 0xFF)
    b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)

let private writeU16Le (dst: byte[]) (off: int) (v: uint16) : unit =
    dst.[off] <- byte (v &&& 0xFFus)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFFus)

let private writeU32Le (dst: byte[]) (off: int) (v: uint32) : unit =
    dst.[off] <- byte (v &&& 0xFFu)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

let private alignUp (value: int) (align: int) : int =
    let mask = align - 1
    (value + mask) &&& (~~~mask)

// Realtek r8152 stores 16-bit VLAN TCI byte-swapped inside opts2/opts3.
let swap16 (v: uint16) : uint16 =
    ((v &&& 0x00FFus) <<< 8) ||| ((v &&& 0xFF00us) >>> 8)

let private hexChar (n: int) : char =
    let v = n &&& 0xF
    if v < 10 then char (int '0' + v)
    else char (int 'A' + (v - 10))

let defaultTxOffload () : TxOffload =
    { FirstSeg = true
      LastSeg = true
      Ipv4Csum = false
      Ipv6Csum = false
      TcpCsum = false
      UdpCsum = false
      TcpHdrOffset = 0
      VlanTag = None }

let defaultRxCsum () : RxCsumStatus =
    { Ipv4Ok = false
      Ipv6Ok = false
      TcpOk = false
      UdpOk = false
      IpFail = false
      TcpFail = false
      UdpFail = false }

let defaultRxFilter () : RxFilter =
    { Promiscuous = false
      Unicast = true
      Multicast = false
      Broadcast = true
      FlowControl = false }

let linkDownStatus () : LinkStatus =
    { LinkUp = false
      SpeedMbps = 0
      FullDuplex = false
      RxFlowControl = false
      TxFlowControl = false }

// ============================================================================
// Chip identification (PLA_TCR0 VERSION parsing)
// ============================================================================

let chipName (family: ChipFamily) : string =
    match family with
    | ChipRtl8152B -> "RTL8152B"
    | ChipRtl8153 -> "RTL8153"
    | ChipRtl8153B -> "RTL8153B"
    | ChipRtl8153C -> "RTL8153C"
    | ChipRtl8156 -> "RTL8156"
    | ChipRtl8156B -> "RTL8156B"

let identifyChip (tcr0: uint32) : R8152Result<ChipInfo> =
    let ver = (tcr0 >>> 16) &&& VERSION_MASK
    match ver with
    | v when v = RTL_VER_01 ->
        R8152Ok { Family = ChipRtl8152B; RawVersion = ver; Revision = 1; MaxSpeedMbps = 100; MaxMtu = MAX_MTU_8152B; MaxTxAgg = MAX_TX_AGG_8152B; MaxRxAgg = MAX_RX_AGG_8152B }
    | v when v = RTL_VER_02 ->
        R8152Ok { Family = ChipRtl8152B; RawVersion = ver; Revision = 2; MaxSpeedMbps = 100; MaxMtu = MAX_MTU_8152B; MaxTxAgg = MAX_TX_AGG_8152B; MaxRxAgg = MAX_RX_AGG_8152B }
    | v when v = RTL_VER_07 ->
        R8152Ok { Family = ChipRtl8152B; RawVersion = ver; Revision = 3; MaxSpeedMbps = 100; MaxMtu = MAX_MTU_8152B; MaxTxAgg = MAX_TX_AGG_8152B; MaxRxAgg = MAX_RX_AGG_8152B }
    | v when v = RTL_VER_03 ->
        R8152Ok { Family = ChipRtl8153; RawVersion = ver; Revision = 1; MaxSpeedMbps = 1000; MaxMtu = MAX_MTU_8153; MaxTxAgg = MAX_TX_AGG_8153; MaxRxAgg = MAX_RX_AGG_8153 }
    | v when v = RTL_VER_04 ->
        R8152Ok { Family = ChipRtl8153; RawVersion = ver; Revision = 2; MaxSpeedMbps = 1000; MaxMtu = MAX_MTU_8153; MaxTxAgg = MAX_TX_AGG_8153; MaxRxAgg = MAX_RX_AGG_8153 }
    | v when v = RTL_VER_05 ->
        R8152Ok { Family = ChipRtl8153; RawVersion = ver; Revision = 3; MaxSpeedMbps = 1000; MaxMtu = MAX_MTU_8153; MaxTxAgg = MAX_TX_AGG_8153; MaxRxAgg = MAX_RX_AGG_8153 }
    | v when v = RTL_VER_06 ->
        R8152Ok { Family = ChipRtl8153; RawVersion = ver; Revision = 4; MaxSpeedMbps = 1000; MaxMtu = MAX_MTU_8153; MaxTxAgg = MAX_TX_AGG_8153; MaxRxAgg = MAX_RX_AGG_8153 }
    | v when v = RTL_VER_08 ->
        R8152Ok { Family = ChipRtl8153B; RawVersion = ver; Revision = 1; MaxSpeedMbps = 1000; MaxMtu = MAX_MTU_8153; MaxTxAgg = MAX_TX_AGG_8153; MaxRxAgg = MAX_RX_AGG_8153 }
    | v when v = RTL_VER_09 ->
        R8152Ok { Family = ChipRtl8153B; RawVersion = ver; Revision = 2; MaxSpeedMbps = 1000; MaxMtu = MAX_MTU_8153; MaxTxAgg = MAX_TX_AGG_8153; MaxRxAgg = MAX_RX_AGG_8153 }
    | v when v = RTL_VER_14 ->
        R8152Ok { Family = ChipRtl8153C; RawVersion = ver; Revision = 1; MaxSpeedMbps = 1000; MaxMtu = MAX_MTU_8153; MaxTxAgg = MAX_TX_AGG_8153; MaxRxAgg = MAX_RX_AGG_8153 }
    | v when v = RTL_VER_10 ->
        R8152Ok { Family = ChipRtl8156; RawVersion = ver; Revision = 1; MaxSpeedMbps = 2500; MaxMtu = MAX_MTU_8156; MaxTxAgg = MAX_TX_AGG_8156; MaxRxAgg = MAX_RX_AGG_8156 }
    | v when v = RTL_VER_11 ->
        R8152Ok { Family = ChipRtl8156; RawVersion = ver; Revision = 2; MaxSpeedMbps = 2500; MaxMtu = MAX_MTU_8156; MaxTxAgg = MAX_TX_AGG_8156; MaxRxAgg = MAX_RX_AGG_8156 }
    | v when v = RTL_VER_12 ->
        R8152Ok { Family = ChipRtl8156B; RawVersion = ver; Revision = 1; MaxSpeedMbps = 2500; MaxMtu = MAX_MTU_8156; MaxTxAgg = MAX_TX_AGG_8156; MaxRxAgg = MAX_RX_AGG_8156 }
    | v when v = RTL_VER_13 ->
        R8152Ok { Family = ChipRtl8156B; RawVersion = ver; Revision = 2; MaxSpeedMbps = 2500; MaxMtu = MAX_MTU_8156; MaxTxAgg = MAX_TX_AGG_8156; MaxRxAgg = MAX_RX_AGG_8156 }
    | v when v = RTL_VER_15 ->
        R8152Ok { Family = ChipRtl8156B; RawVersion = ver; Revision = 3; MaxSpeedMbps = 2500; MaxMtu = MAX_MTU_8156; MaxTxAgg = MAX_TX_AGG_8156; MaxRxAgg = MAX_RX_AGG_8156 }
    | _ ->
        R8152Err ErrUnknownChipVersion

// ============================================================================
// Vendor control transfer framing & byte-enable validation
// ============================================================================

let isValidMcuType (mcuType: uint16) : bool =
    mcuType = MCU_TYPE_PLA || mcuType = MCU_TYPE_USB

let private isContiguousNibble (nibble: int) : bool =
    nibble = 0x1 || nibble = 0x2 || nibble = 0x4 || nibble = 0x8
    || nibble = 0x3 || nibble = 0x6 || nibble = 0xC
    || nibble = 0x7 || nibble = 0xE
    || nibble = 0xF

let private isStartAnchoredNibble (nibble: int) : bool =
    // Multi-dword first word: contiguous ones extending to bit 3.
    nibble = 0xF || nibble = 0xE || nibble = 0xC || nibble = 0x8

let private isEndAnchoredNibble (nibble: int) : bool =
    // Multi-dword last word: contiguous ones starting at bit 0.
    nibble = 0x1 || nibble = 0x3 || nibble = 0x7 || nibble = 0xF

let validateByteEnable (byteEn: byte) (transferLen: int) : bool =
    if transferLen <= 0 || transferLen > MAX_REG_TRANSFER_LEN || (transferLen % 4) <> 0 then
        false
    else
        let startEn = int (byteEn &&& BYTE_EN_START_MASK)
        let endEn = int ((byteEn &&& BYTE_EN_END_MASK) >>> 4)
        if startEn = 0 || endEn = 0 then
            false
        elif transferLen = 4 then
            startEn = endEn && isContiguousNibble startEn
        else
            isStartAnchoredNibble startEn && isEndAnchoredNibble endEn

let computeByteEnable (offsetInDword: int) (len: int) : R8152Result<byte> =
    if offsetInDword < 0 || offsetInDword > 3 then
        R8152Err ErrMisalignedAddress
    elif len <= 0 || len > MAX_REG_TRANSFER_LEN then
        R8152Err ErrInvalidLength
    else
        let total = offsetInDword + len
        let transferLen = alignUp total 4
        if transferLen > MAX_REG_TRANSFER_LEN then
            R8152Err ErrInvalidLength
        elif transferLen = 4 then
            let mask = ((1 <<< len) - 1) <<< offsetInDword
            R8152Ok (byte ((mask <<< 4) ||| mask))
        else
            let startMask = (0xF <<< offsetInDword) &&& 0xF
            let endRem = total % 4
            let endBytes = if endRem = 0 then 4 else endRem
            let endMask = (1 <<< endBytes) - 1
            R8152Ok (byte ((endMask <<< 4) ||| startMask))

let makeRegReadRaw (mcuType: uint16) (alignedAddr: uint16) (byteEn: byte) (transferLen: int) : R8152Result<UsbSetupPacket> =
    if not (isValidMcuType mcuType) then
        R8152Err ErrInvalidMcuType
    elif (int alignedAddr &&& 3) <> 0 then
        R8152Err ErrMisalignedAddress
    elif not (validateByteEnable byteEn transferLen) then
        R8152Err ErrBadByteEnable
    else
        R8152Ok
            { RequestType = USB_REQ_TYPE_VENDOR_DEV_IN
              Request = RTL8152_REQ_GET_REGS
              Value = alignedAddr
              Index = mcuType ||| uint16 (int byteEn &&& 0xFF)
              Length = uint16 transferLen }

let makeRegWriteRaw (mcuType: uint16) (alignedAddr: uint16) (byteEn: byte) (data: byte[]) : R8152Result<RegTransfer> =
    let transferLen = data.Length
    if not (isValidMcuType mcuType) then
        R8152Err ErrInvalidMcuType
    elif (int alignedAddr &&& 3) <> 0 then
        R8152Err ErrMisalignedAddress
    elif not (validateByteEnable byteEn transferLen) then
        R8152Err ErrBadByteEnable
    else
        let copy = Array.init transferLen (fun i -> data.[i])
        R8152Ok
            { Setup =
                { RequestType = USB_REQ_TYPE_VENDOR_DEV_OUT
                  Request = RTL8152_REQ_SET_REGS
                  Value = alignedAddr
                  Index = mcuType ||| uint16 (int byteEn &&& 0xFF)
                  Length = uint16 transferLen }
              Data = copy
              LogicalLength = transferLen
              OffsetInDword = 0 }

let makeRegReadSetup (mcuType: uint16) (regAddr: uint16) (len: int) : R8152Result<UsbSetupPacket> =
    if not (isValidMcuType mcuType) then
        R8152Err ErrInvalidMcuType
    elif len <= 0 || len > MAX_REG_TRANSFER_LEN then
        R8152Err ErrInvalidLength
    else
        let addrInt = int regAddr &&& 0xFFFF
        let off = addrInt &&& 3
        let aligned = uint16 (addrInt &&& 0xFFFC)
        let transferLen = alignUp (off + len) 4
        if addrInt + len > 0x10000 then
            R8152Err ErrInvalidLength
        else
            match computeByteEnable off len with
            | R8152Err e -> R8152Err e
            | R8152Ok byteen -> makeRegReadRaw mcuType aligned byteen transferLen

let makeRegWrite (mcuType: uint16) (regAddr: uint16) (data: byte[]) : R8152Result<RegTransfer> =
    if not (isValidMcuType mcuType) then
        R8152Err ErrInvalidMcuType
    elif data.Length <= 0 || data.Length > MAX_REG_TRANSFER_LEN then
        R8152Err ErrInvalidLength
    else
        let addrInt = int regAddr &&& 0xFFFF
        let off = addrInt &&& 3
        let aligned = uint16 (addrInt &&& 0xFFFC)
        let transferLen = alignUp (off + data.Length) 4
        if addrInt + data.Length > 0x10000 || transferLen > MAX_REG_TRANSFER_LEN then
            R8152Err ErrInvalidLength
        else
            match computeByteEnable off data.Length with
            | R8152Err e -> R8152Err e
            | R8152Ok byteen ->
                let wire = Array.zeroCreate<byte> transferLen
                copyBytes data 0 wire off data.Length
                R8152Ok
                    { Setup =
                        { RequestType = USB_REQ_TYPE_VENDOR_DEV_OUT
                          Request = RTL8152_REQ_SET_REGS
                          Value = aligned
                          Index = mcuType ||| uint16 (int byteen &&& 0xFF)
                          Length = uint16 transferLen }
                      Data = wire
                      LogicalLength = data.Length
                      OffsetInDword = off }

let extractRegReadBytes (offsetInDword: int) (len: int) (wireBuf: byte[]) : R8152Result<byte[]> =
    if offsetInDword < 0 || offsetInDword > 3 then
        R8152Err ErrMisalignedAddress
    elif len <= 0 || len > MAX_REG_TRANSFER_LEN then
        R8152Err ErrInvalidLength
    elif wireBuf.Length < offsetInDword + len then
        R8152Err ErrBufferTooShort
    else
        let outBuf = Array.zeroCreate<byte> len
        copyBytes wireBuf offsetInDword outBuf 0 len
        R8152Ok outBuf

// ============================================================================
// MAC address, RX filter, MTU/RMS, PHY status & control register helpers
// ============================================================================

let isValidMac (mac: byte[]) : bool =
    if mac.Length <> 6 then
        false
    else
        let nonZero =
            mac.[0] <> 0uy || mac.[1] <> 0uy || mac.[2] <> 0uy
            || mac.[3] <> 0uy || mac.[4] <> 0uy || mac.[5] <> 0uy
        let isUnicast = (mac.[0] &&& 0x01uy) = 0uy
        nonZero && isUnicast

let formatMac (mac: byte[]) : string =
    if mac.Length <> 6 then
        ""
    else
        let chars = Array.zeroCreate<char> 17
        let mutable i = 0
        while i < 6 do
            let v = int mac.[i] &&& 0xFF
            let p = i * 3
            chars.[p] <- hexChar (v >>> 4)
            chars.[p + 1] <- hexChar v
            if i < 5 then
                chars.[p + 2] <- ':'
            i <- i + 1
        System.String(chars)

let makeReadVersion () : UsbSetupPacket =
    match makeRegReadSetup MCU_TYPE_PLA PLA_TCR0 4 with
    | R8152Ok s -> s
    | R8152Err _ ->
        // Unreachable for valid constant arguments.
        { RequestType = USB_REQ_TYPE_VENDOR_DEV_IN
          Request = RTL8152_REQ_GET_REGS
          Value = PLA_TCR0
          Index = MCU_TYPE_PLA ||| uint16 (int BYTE_EN_DWORD)
          Length = 4us }

let makeReadMac () : UsbSetupPacket =
    match makeRegReadSetup MCU_TYPE_PLA PLA_IDR 6 with
    | R8152Ok s -> s
    | R8152Err _ ->
        { RequestType = USB_REQ_TYPE_VENDOR_DEV_IN
          Request = RTL8152_REQ_GET_REGS
          Value = PLA_IDR
          Index = MCU_TYPE_PLA ||| uint16 (int BYTE_EN_SIX_BYTES)
          Length = 8us }

let parseMacFromReg (wireBuf: byte[]) : R8152Result<byte[]> =
    if wireBuf.Length < 6 then
        R8152Err ErrBufferTooShort
    else
        let mac = Array.init 6 (fun i -> wireBuf.[i])
        if isValidMac mac then R8152Ok mac
        else R8152Err ErrInvalidMac

let encodeRxFilter (filter: RxFilter) : uint32 =
    let mutable rcr = 0u
    if filter.Promiscuous then rcr <- rcr ||| RCR_AAP
    if filter.Unicast then rcr <- rcr ||| RCR_APM
    if filter.Multicast then rcr <- rcr ||| RCR_AM
    if filter.Broadcast then rcr <- rcr ||| RCR_AB
    if filter.FlowControl then rcr <- rcr ||| RCR_ACPT_FLOW
    rcr

let decodeRxFilter (rcr: uint32) : RxFilter =
    { Promiscuous = (rcr &&& RCR_AAP) <> 0u
      Unicast = (rcr &&& RCR_APM) <> 0u
      Multicast = (rcr &&& RCR_AM) <> 0u
      Broadcast = (rcr &&& RCR_AB) <> 0u
      FlowControl = (rcr &&& RCR_ACPT_FLOW) <> 0u }

let makeReadRxFilter () : UsbSetupPacket =
    match makeRegReadSetup MCU_TYPE_PLA PLA_RCR 4 with
    | R8152Ok s -> s
    | R8152Err _ ->
        { RequestType = USB_REQ_TYPE_VENDOR_DEV_IN
          Request = RTL8152_REQ_GET_REGS
          Value = PLA_RCR
          Index = MCU_TYPE_PLA ||| uint16 (int BYTE_EN_DWORD)
          Length = 4us }

let makeWriteRxFilterMask (rcr: uint32) : R8152Result<RegTransfer> =
    if (rcr &&& (~~~RCR_VALID_MASK)) <> 0u then
        R8152Err ErrInvalidFilter
    else
        let buf = Array.zeroCreate<byte> 4
        writeU32Le buf 0 rcr
        makeRegWrite MCU_TYPE_PLA PLA_RCR buf

let makeWriteRxFilter (filter: RxFilter) : R8152Result<RegTransfer> =
    makeWriteRxFilterMask (encodeRxFilter filter)

let computeRms (mtu: int) (includeVlan: bool) : int =
    mtu + ETH_HDR_LEN + ETH_FCS_LEN + (if includeVlan then ETH_VLAN_LEN else 0)

let makeReadRms () : UsbSetupPacket =
    match makeRegReadSetup MCU_TYPE_PLA PLA_RMS 2 with
    | R8152Ok s -> s
    | R8152Err _ ->
        { RequestType = USB_REQ_TYPE_VENDOR_DEV_IN
          Request = RTL8152_REQ_GET_REGS
          Value = 0xC014us
          Index = MCU_TYPE_PLA ||| 0x00CCus
          Length = 4us }

let makeWriteMtu (chip: ChipInfo) (mtu: int) (includeVlan: bool) : R8152Result<RegTransfer> =
    if mtu < MIN_MTU || mtu > chip.MaxMtu then
        R8152Err ErrInvalidMtu
    else
        let rms = computeRms mtu includeVlan
        let buf = Array.zeroCreate<byte> 2
        writeU16Le buf 0 (uint16 rms)
        makeRegWrite MCU_TYPE_PLA PLA_RMS buf

let makeReadPhyStatus () : UsbSetupPacket =
    match makeRegReadSetup MCU_TYPE_PLA PLA_PHYSTATUS 2 with
    | R8152Ok s -> s
    | R8152Err _ ->
        { RequestType = USB_REQ_TYPE_VENDOR_DEV_IN
          Request = RTL8152_REQ_GET_REGS
          Value = PLA_PHYSTATUS
          Index = MCU_TYPE_PLA ||| uint16 (int BYTE_EN_WORD)
          Length = 4us }

let decodePhyStatus (chip: ChipInfo) (phyStatus: uint16) : R8152Result<LinkStatus> =
    if (phyStatus &&& PHYSTATUS_LINK) = 0us then
        R8152Ok (linkDownStatus ())
    else
        let s10 = (phyStatus &&& PHYSTATUS_10M) <> 0us
        let s100 = (phyStatus &&& PHYSTATUS_100M) <> 0us
        let s1000 = (phyStatus &&& PHYSTATUS_1000M) <> 0us
        let s2500 = (phyStatus &&& PHYSTATUS_2500M) <> 0us
        let count =
            (if s10 then 1 else 0)
            + (if s100 then 1 else 0)
            + (if s1000 then 1 else 0)
            + (if s2500 then 1 else 0)
        if count <> 1 then
            R8152Err ErrInvalidLinkSpeed
        else
            let speed =
                if s2500 then 2500
                elif s1000 then 1000
                elif s100 then 100
                else 10
            if speed > chip.MaxSpeedMbps then
                R8152Err ErrInvalidLinkSpeed
            else
                R8152Ok
                    { LinkUp = true
                      SpeedMbps = speed
                      FullDuplex = (phyStatus &&& PHYSTATUS_FULL_DUP) <> 0us
                      RxFlowControl = (phyStatus &&& PHYSTATUS_RX_FLOW) <> 0us
                      TxFlowControl = (phyStatus &&& PHYSTATUS_TX_FLOW) <> 0us }

let makeReadPlaCr () : UsbSetupPacket =
    match makeRegReadSetup MCU_TYPE_PLA PLA_CR 1 with
    | R8152Ok s -> s
    | R8152Err _ ->
        { RequestType = USB_REQ_TYPE_VENDOR_DEV_IN
          Request = RTL8152_REQ_GET_REGS
          Value = 0xE810us
          Index = MCU_TYPE_PLA ||| 0x0088us
          Length = 4us }

let makeResetCmd () : RegTransfer =
    match makeRegWrite MCU_TYPE_PLA PLA_CR [| CR_RST |] with
    | R8152Ok t -> t
    | R8152Err _ ->
        { Setup =
            { RequestType = USB_REQ_TYPE_VENDOR_DEV_OUT
              Request = RTL8152_REQ_SET_REGS
              Value = 0xE810us
              Index = MCU_TYPE_PLA ||| 0x0088us
              Length = 4us }
          Data = [| 0uy; 0uy; 0uy; CR_RST |]
          LogicalLength = 1
          OffsetInDword = 3 }

let isResetComplete (plaCr: byte) : bool =
    (plaCr &&& CR_RST) = 0uy

let makeEnableCmd (enableRx: bool) (enableTx: bool) : RegTransfer =
    let mutable v = 0uy
    if enableRx then v <- v ||| CR_RE
    if enableTx then v <- v ||| CR_TE
    match makeRegWrite MCU_TYPE_PLA PLA_CR [| v |] with
    | R8152Ok t -> t
    | R8152Err _ ->
        { Setup =
            { RequestType = USB_REQ_TYPE_VENDOR_DEV_OUT
              Request = RTL8152_REQ_SET_REGS
              Value = 0xE810us
              Index = MCU_TYPE_PLA ||| 0x0088us
              Length = 4us }
          Data = [| 0uy; 0uy; 0uy; v |]
          LogicalLength = 1
          OffsetInDword = 3 }

let makeUnlockConfigRegs () : RegTransfer =
    match makeRegWrite MCU_TYPE_PLA PLA_CRWECR [| CRWECR_CONFIG |] with
    | R8152Ok t -> t
    | R8152Err _ ->
        { Setup =
            { RequestType = USB_REQ_TYPE_VENDOR_DEV_OUT
              Request = RTL8152_REQ_SET_REGS
              Value = PLA_CRWECR
              Index = MCU_TYPE_PLA ||| uint16 (int BYTE_EN_BYTE)
              Length = 4us }
          Data = [| CRWECR_CONFIG; 0uy; 0uy; 0uy |]
          LogicalLength = 1
          OffsetInDword = 0 }

let makeLockConfigRegs () : RegTransfer =
    match makeRegWrite MCU_TYPE_PLA PLA_CRWECR [| CRWECR_NORMAL |] with
    | R8152Ok t -> t
    | R8152Err _ ->
        { Setup =
            { RequestType = USB_REQ_TYPE_VENDOR_DEV_OUT
              Request = RTL8152_REQ_SET_REGS
              Value = PLA_CRWECR
              Index = MCU_TYPE_PLA ||| uint16 (int BYTE_EN_BYTE)
              Length = 4us }
          Data = [| CRWECR_NORMAL; 0uy; 0uy; 0uy |]
          LogicalLength = 1
          OffsetInDword = 0 }

let makeInitSequence (chip: ChipInfo) (mtu: int) (includeVlan: bool) (filter: RxFilter) : R8152Result<RegTransfer[]> =
    match makeWriteMtu chip mtu includeVlan with
    | R8152Err e -> R8152Err e
    | R8152Ok rmsTx ->
        match makeWriteRxFilter filter with
        | R8152Err e -> R8152Err e
        | R8152Ok rcrTx ->
            let seq = Array.zeroCreate<RegTransfer> 6
            seq.[0] <- makeResetCmd ()
            seq.[1] <- makeUnlockConfigRegs ()
            seq.[2] <- rmsTx
            seq.[3] <- rcrTx
            seq.[4] <- makeLockConfigRegs ()
            seq.[5] <- makeEnableCmd true true
            R8152Ok seq

// ============================================================================
// TX & RX bulk descriptor codecs (single & multi-frame aggregation)
// ============================================================================

let validateTxOffload (offload: TxOffload) : R8152Result<unit> =
    if offload.TcpHdrOffset < 0 || offload.TcpHdrOffset > TX_TCPHO_MAX then
        R8152Err ErrBadTxDesc
    elif offload.Ipv4Csum && offload.Ipv6Csum then
        R8152Err ErrBadTxDesc
    elif offload.TcpCsum && offload.UdpCsum then
        R8152Err ErrBadTxDesc
    elif (offload.TcpCsum || offload.UdpCsum) && not (offload.Ipv4Csum || offload.Ipv6Csum) then
        R8152Err ErrBadTxDesc
    else
        R8152Ok ()

let encodeTxDesc (frameLen: int) (offload: TxOffload) (dst: byte[]) (off: int) : R8152Result<unit> =
    if off < 0 || off + TX_DESC_LEN > dst.Length then
        R8152Err ErrBufferTooShort
    elif frameLen <= 0 || uint32 frameLen > TX_LEN_MASK then
        R8152Err ErrInvalidLength
    else
        match validateTxOffload offload with
        | R8152Err e -> R8152Err e
        | R8152Ok () ->
            let mutable opts1 = uint32 frameLen
            if offload.FirstSeg then opts1 <- opts1 ||| TX_FS
            if offload.LastSeg then opts1 <- opts1 ||| TX_LS
            let mutable opts2 = 0u
            if offload.Ipv4Csum then opts2 <- opts2 ||| TX_IPV4_CS
            if offload.Ipv6Csum then opts2 <- opts2 ||| TX_IPV6_CS
            if offload.TcpCsum then opts2 <- opts2 ||| TX_TCP_CS
            if offload.UdpCsum then opts2 <- opts2 ||| TX_UDP_CS
            if offload.TcpCsum || offload.UdpCsum then
                opts2 <- opts2 ||| ((uint32 offload.TcpHdrOffset &&& TX_TCPHO_MASK) <<< TX_TCPHO_SHIFT)
            match offload.VlanTag with
            | Some tci ->
                opts2 <- opts2 ||| TX_VLAN_TAG ||| uint32 (swap16 tci)
            | None -> ()
            writeU32Le dst off opts1
            writeU32Le dst (off + 4) opts2
            R8152Ok ()

let decodeTxDesc (buf: byte[]) (off: int) : R8152Result<TxDesc> =
    if off < 0 || off + TX_DESC_LEN > buf.Length then
        R8152Err ErrBufferTooShort
    else
        let opts1 = readU32Le buf off
        let opts2 = readU32Le buf (off + 4)
        let len = int (opts1 &&& TX_LEN_MASK)
        if len <= 0 then
            R8152Err ErrBadTxDesc
        else
            let vlan =
                if (opts2 &&& TX_VLAN_TAG) <> 0u then
                    Some (swap16 (uint16 (opts2 &&& TX_VLAN_MASK)))
                else
                    None
            let offload =
                { FirstSeg = (opts1 &&& TX_FS) <> 0u
                  LastSeg = (opts1 &&& TX_LS) <> 0u
                  Ipv4Csum = (opts2 &&& TX_IPV4_CS) <> 0u
                  Ipv6Csum = (opts2 &&& TX_IPV6_CS) <> 0u
                  TcpCsum = (opts2 &&& TX_TCP_CS) <> 0u
                  UdpCsum = (opts2 &&& TX_UDP_CS) <> 0u
                  TcpHdrOffset = int ((opts2 >>> TX_TCPHO_SHIFT) &&& TX_TCPHO_MASK)
                  VlanTag = vlan }
            match validateTxOffload offload with
            | R8152Err e -> R8152Err e
            | R8152Ok () ->
                R8152Ok
                    { Length = len
                      Opts1 = opts1
                      Opts2 = opts2
                      Offload = offload }

let encodeRxDesc
    (pktLenWithFcs: int)
    (crcError: bool)
    (csum: RxCsumStatus)
    (vlanTag: uint16 option)
    (dst: byte[])
    (off: int)
    : R8152Result<unit> =
    if off < 0 || off + RX_DESC_LEN > dst.Length then
        R8152Err ErrBufferTooShort
    elif pktLenWithFcs < 0 || uint32 pktLenWithFcs > RX_LEN_MASK then
        R8152Err ErrInvalidLength
    else
        let mutable opts1 = uint32 pktLenWithFcs &&& RX_LEN_MASK
        if crcError then opts1 <- opts1 ||| RX_CRC_ERR
        let mutable opts2 = 0u
        if csum.Ipv4Ok then opts2 <- opts2 ||| RX_IPV4_CS
        if csum.Ipv6Ok then opts2 <- opts2 ||| RX_IPV6_CS
        if csum.TcpOk then opts2 <- opts2 ||| RX_TCP_CS
        if csum.UdpOk then opts2 <- opts2 ||| RX_UDP_CS
        let mutable opts3 = 0u
        if csum.IpFail then opts3 <- opts3 ||| RX_IPF
        if csum.TcpFail then opts3 <- opts3 ||| RX_TCPF
        if csum.UdpFail then opts3 <- opts3 ||| RX_UDPF
        match vlanTag with
        | Some tci ->
            opts3 <- opts3 ||| RX_VLAN_TAG ||| uint32 (swap16 tci)
        | None -> ()
        writeU32Le dst off opts1
        writeU32Le dst (off + 4) opts2
        writeU32Le dst (off + 8) opts3
        writeU32Le dst (off + 12) 0u
        writeU32Le dst (off + 16) 0u
        writeU32Le dst (off + 20) 0u
        R8152Ok ()

let decodeRxDesc (buf: byte[]) (off: int) : R8152Result<RxDesc> =
    if off < 0 || off + RX_DESC_LEN > buf.Length then
        R8152Err ErrBufferTooShort
    else
        let opts1 = readU32Le buf off
        let opts2 = readU32Le buf (off + 4)
        let opts3 = readU32Le buf (off + 8)
        let pktLen = int (opts1 &&& RX_LEN_MASK)
        let crcErr = (opts1 &&& RX_CRC_ERR) <> 0u
        let csum =
            { Ipv4Ok = (opts2 &&& RX_IPV4_CS) <> 0u
              Ipv6Ok = (opts2 &&& RX_IPV6_CS) <> 0u
              TcpOk = (opts2 &&& RX_TCP_CS) <> 0u
              UdpOk = (opts2 &&& RX_UDP_CS) <> 0u
              IpFail = (opts3 &&& RX_IPF) <> 0u
              TcpFail = (opts3 &&& RX_TCPF) <> 0u
              UdpFail = (opts3 &&& RX_UDPF) <> 0u }
        let vlan =
            if (opts3 &&& RX_VLAN_TAG) <> 0u then
                Some (swap16 (uint16 (opts3 &&& RX_VLAN_MASK)))
            else
                None
        R8152Ok
            { PacketLength = pktLen
              CrcError = crcErr
              Csum = csum
              VlanTag = vlan
              Opts1 = opts1
              Opts2 = opts2
              Opts3 = opts3 }

let encodeTxBatch
    (maxMtu: int)
    (maxAgg: int)
    (frames: byte[][])
    (offloads: TxOffload[])
    : R8152Result<byte[]> =
    if frames.Length = 0 then
        R8152Err ErrNoFrames
    elif frames.Length > maxAgg then
        R8152Err ErrTooManyFrames
    elif offloads.Length <> frames.Length then
        R8152Err ErrInvalidLength
    else
        let maxFrameLen = maxMtu + ETH_HDR_LEN + ETH_VLAN_LEN
        let mutable totalLen = 0
        let mutable err: R8152Error option = None
        let mutable i = 0
        while i < frames.Length && err.IsNone do
            let fLen = frames.[i].Length
            let offl = offloads.[i]
            if fLen < ETH_HDR_LEN then
                err <- Some ErrFrameTooShort
            elif fLen > maxFrameLen then
                err <- Some ErrFrameTooLarge
            elif not offl.FirstSeg || not offl.LastSeg then
                err <- Some ErrBadTxDesc
            else
                match validateTxOffload offl with
                | R8152Err e -> err <- Some e
                | R8152Ok () ->
                    totalLen <- totalLen + alignUp (TX_DESC_LEN + fLen) TX_ALIGN
            i <- i + 1
        match err with
        | Some e -> R8152Err e
        | None ->
            let outBuf = Array.zeroCreate<byte> totalLen
            let mutable pos = 0
            let mutable j = 0
            while j < frames.Length && err.IsNone do
                let f = frames.[j]
                match encodeTxDesc f.Length offloads.[j] outBuf pos with
                | R8152Err e -> err <- Some e
                | R8152Ok () ->
                    copyBytes f 0 outBuf (pos + TX_DESC_LEN) f.Length
                    pos <- pos + alignUp (TX_DESC_LEN + f.Length) TX_ALIGN
                j <- j + 1
            match err with
            | Some e -> R8152Err e
            | None -> R8152Ok outBuf

let decodeTxBatch (maxMtu: int) (maxAgg: int) (buf: byte[]) : R8152Result<DecodedTxFrame[]> =
    if buf.Length = 0 then
        R8152Err ErrNoFrames
    elif buf.Length < TX_DESC_LEN then
        R8152Err ErrBufferTooShort
    else
        let maxFrameLen = maxMtu + ETH_HDR_LEN + ETH_VLAN_LEN
        let outFrames = Array.zeroCreate<DecodedTxFrame> maxAgg
        let mutable count = 0
        let mutable pos = 0
        let mutable err: R8152Error option = None
        let mutable doneLoop = false
        while pos < buf.Length && not doneLoop && err.IsNone do
            if (pos &&& (TX_ALIGN - 1)) <> 0 then
                err <- Some ErrMisalignedFrame
            elif buf.Length - pos < TX_DESC_LEN then
                err <- Some ErrBufferTooShort
            elif count >= maxAgg then
                err <- Some ErrTooManyFrames
            else
                match decodeTxDesc buf pos with
                | R8152Err e -> err <- Some e
                | R8152Ok desc ->
                    if desc.Length < ETH_HDR_LEN then
                        err <- Some ErrFrameTooShort
                    elif desc.Length > maxFrameLen then
                        err <- Some ErrFrameTooLarge
                    elif not desc.Offload.FirstSeg || not desc.Offload.LastSeg then
                        err <- Some ErrBadTxDesc
                    else
                        let endOfFrame = pos + TX_DESC_LEN + desc.Length
                        let nextPos = pos + alignUp (TX_DESC_LEN + desc.Length) TX_ALIGN
                        if endOfFrame > buf.Length then
                            err <- Some ErrBufferTooShort
                        elif endOfFrame < buf.Length && buf.Length < nextPos then
                            err <- Some ErrMisalignedFrame
                        else
                            let frame = Array.zeroCreate<byte> desc.Length
                            copyBytes buf (pos + TX_DESC_LEN) frame 0 desc.Length
                            outFrames.[count] <- { Desc = desc; Frame = frame }
                            count <- count + 1
                            if endOfFrame = buf.Length || nextPos = buf.Length then
                                doneLoop <- true
                            else
                                pos <- nextPos
        match err with
        | Some e -> R8152Err e
        | None ->
            if count = 0 then
                R8152Err ErrNoFrames
            else
                R8152Ok (Array.init count (fun idx -> outFrames.[idx]))

let encodeRxBatch
    (maxMtu: int)
    (maxAgg: int)
    (inputs: RxFrameInput[])
    (appendZeroFcs: bool)
    : R8152Result<byte[]> =
    if inputs.Length = 0 then
        R8152Err ErrNoFrames
    elif inputs.Length > maxAgg then
        R8152Err ErrTooManyFrames
    else
        let maxFrameLen = maxMtu + ETH_HDR_LEN + ETH_VLAN_LEN
        let fcsExtra = if appendZeroFcs then ETH_FCS_LEN else 0
        let mutable totalLen = 0
        let mutable err: R8152Error option = None
        let mutable i = 0
        while i < inputs.Length && err.IsNone do
            let rawLen = inputs.[i].Frame.Length
            let wireLen = rawLen + fcsExtra
            let payloadLen = wireLen - ETH_FCS_LEN
            if wireLen < ETH_HDR_LEN + ETH_FCS_LEN then
                err <- Some ErrFrameTooShort
            elif payloadLen > maxFrameLen then
                err <- Some ErrFrameTooLarge
            else
                totalLen <- totalLen + alignUp (RX_DESC_LEN + wireLen) RX_ALIGN
            i <- i + 1
        match err with
        | Some e -> R8152Err e
        | None ->
            let outBuf = Array.zeroCreate<byte> totalLen
            let mutable pos = 0
            let mutable j = 0
            while j < inputs.Length && err.IsNone do
                let inp = inputs.[j]
                let wireLen = inp.Frame.Length + fcsExtra
                match encodeRxDesc wireLen inp.CrcError inp.Csum inp.VlanTag outBuf pos with
                | R8152Err e -> err <- Some e
                | R8152Ok () ->
                    copyBytes inp.Frame 0 outBuf (pos + RX_DESC_LEN) inp.Frame.Length
                    pos <- pos + alignUp (RX_DESC_LEN + wireLen) RX_ALIGN
                j <- j + 1
            match err with
            | Some e -> R8152Err e
            | None -> R8152Ok outBuf

let decodeRxBatch
    (maxMtu: int)
    (maxAgg: int)
    (stripFcs: bool)
    (buf: byte[])
    : R8152Result<DecodedRxFrame[]> =
    if buf.Length = 0 then
        R8152Err ErrNoFrames
    elif buf.Length < RX_DESC_LEN then
        R8152Err ErrBufferTooShort
    else
        let maxFrameLen = maxMtu + ETH_HDR_LEN + ETH_VLAN_LEN
        let maxWireLen = maxFrameLen + ETH_FCS_LEN
        let outFrames = Array.zeroCreate<DecodedRxFrame> maxAgg
        let mutable count = 0
        let mutable pos = 0
        let mutable err: R8152Error option = None
        let mutable doneLoop = false
        while pos < buf.Length && not doneLoop && err.IsNone do
            if (pos &&& (RX_ALIGN - 1)) <> 0 then
                err <- Some ErrMisalignedFrame
            elif buf.Length - pos < RX_DESC_LEN then
                err <- Some ErrBufferTooShort
            elif count >= maxAgg then
                err <- Some ErrTooManyFrames
            else
                match decodeRxDesc buf pos with
                | R8152Err e -> err <- Some e
                | R8152Ok desc ->
                    if desc.CrcError then
                        err <- Some ErrRxCrcError
                    elif desc.PacketLength < ETH_HDR_LEN + ETH_FCS_LEN then
                        err <- Some ErrFrameTooShort
                    elif desc.PacketLength > maxWireLen then
                        err <- Some ErrFrameTooLarge
                    else
                        let endOfFrame = pos + RX_DESC_LEN + desc.PacketLength
                        let nextPos = pos + alignUp (RX_DESC_LEN + desc.PacketLength) RX_ALIGN
                        if endOfFrame > buf.Length then
                            err <- Some ErrBufferTooShort
                        elif endOfFrame < buf.Length && buf.Length < nextPos then
                            err <- Some ErrMisalignedFrame
                        else
                            let outLen =
                                if stripFcs then desc.PacketLength - ETH_FCS_LEN
                                else desc.PacketLength
                            let frame = Array.zeroCreate<byte> outLen
                            copyBytes buf (pos + RX_DESC_LEN) frame 0 outLen
                            outFrames.[count] <-
                                { Desc = desc
                                  Frame = frame
                                  FrameHasFcs = not stripFcs }
                            count <- count + 1
                            if endOfFrame = buf.Length || nextPos = buf.Length then
                                doneLoop <- true
                            else
                                pos <- nextPos
        match err with
        | Some e -> R8152Err e
        | None ->
            if count = 0 then
                R8152Err ErrNoFrames
            else
                R8152Ok (Array.init count (fun idx -> outFrames.[idx]))

// ============================================================================
// Stateful controller core (all mutable state lives inside R8152State)
// ============================================================================

let createState (chip: ChipInfo) (mac: byte[]) : R8152Result<R8152State> =
    if not (isValidMac mac) then
        R8152Err ErrInvalidMac
    else
        let stats =
            { RxFrames = 0L
              TxFrames = 0L
              RxBytes = 0L
              TxBytes = 0L
              RxDrops = 0L
              TxDrops = 0L
              RxBatches = 0L
              TxBatches = 0L
              MalformedDescs = 0L
              CrcErrors = 0L
              CsumErrors = 0L
              VlanTaggedRx = 0L
              VlanTaggedTx = 0L
              LinkFlaps = 0L
              Resets = 0L }
        let macCopy = Array.init 6 (fun i -> mac.[i])
        let defFilter = encodeRxFilter (defaultRxFilter ())
        R8152Ok
            { Chip = chip
              MacAddress = macCopy
              EnabledRx = false
              EnabledTx = false
              Mtu = DEFAULT_MTU
              Rms = computeRms DEFAULT_MTU false
              RxFilterMask = defFilter
              Link = linkDownStatus ()
              ResetPending = false
              Stats = stats }

let beginReset (state: R8152State) : RegTransfer =
    if state.Link.LinkUp then
        state.Stats.LinkFlaps <- state.Stats.LinkFlaps + 1L
    state.ResetPending <- true
    state.EnabledRx <- false
    state.EnabledTx <- false
    state.Link <- linkDownStatus ()
    state.Stats.Resets <- state.Stats.Resets + 1L
    makeResetCmd ()

let completeReset (state: R8152State) (plaCr: byte) : R8152Result<unit> =
    if not state.ResetPending then
        R8152Err ErrInvalidState
    elif not (isResetComplete plaCr) then
        R8152Err ErrInvalidState
    else
        state.ResetPending <- false
        state.EnabledRx <- (plaCr &&& CR_RE) <> 0uy
        state.EnabledTx <- (plaCr &&& CR_TE) <> 0uy
        R8152Ok ()

let applyEnable (state: R8152State) (enableRx: bool) (enableTx: bool) : R8152Result<RegTransfer> =
    if state.ResetPending then
        R8152Err ErrInvalidState
    else
        state.EnabledRx <- enableRx
        state.EnabledTx <- enableTx
        R8152Ok (makeEnableCmd enableRx enableTx)

let applyRxFilter (state: R8152State) (filter: RxFilter) : R8152Result<RegTransfer> =
    if state.ResetPending then
        R8152Err ErrInvalidState
    else
        match makeWriteRxFilter filter with
        | R8152Ok tx ->
            state.RxFilterMask <- encodeRxFilter filter
            R8152Ok tx
        | R8152Err e -> R8152Err e

let applyMtu (state: R8152State) (mtu: int) (includeVlan: bool) : R8152Result<RegTransfer> =
    if state.ResetPending then
        R8152Err ErrInvalidState
    else
        match makeWriteMtu state.Chip mtu includeVlan with
        | R8152Ok tx ->
            state.Mtu <- mtu
            state.Rms <- computeRms mtu includeVlan
            R8152Ok tx
        | R8152Err e -> R8152Err e

let applyPhyStatus (state: R8152State) (phyStatus: uint16) : R8152Result<LinkStatus> =
    match decodePhyStatus state.Chip phyStatus with
    | R8152Ok nextLink ->
        if state.Link.LinkUp && not nextLink.LinkUp then
            state.Stats.LinkFlaps <- state.Stats.LinkFlaps + 1L
        state.Link <- nextLink
        R8152Ok nextLink
    | R8152Err e -> R8152Err e

let transmitBatch (state: R8152State) (frames: byte[][]) (offloads: TxOffload[]) : R8152Result<byte[]> =
    if state.ResetPending then
        state.Stats.TxDrops <- state.Stats.TxDrops + int64 frames.Length
        R8152Err ErrInvalidState
    elif not state.EnabledTx then
        state.Stats.TxDrops <- state.Stats.TxDrops + int64 frames.Length
        R8152Err ErrNotEnabled
    elif not state.Link.LinkUp then
        state.Stats.TxDrops <- state.Stats.TxDrops + int64 frames.Length
        R8152Err ErrLinkDown
    else
        match encodeTxBatch state.Mtu state.Chip.MaxTxAgg frames offloads with
        | R8152Ok buf ->
            state.Stats.TxBatches <- state.Stats.TxBatches + 1L
            state.Stats.TxFrames <- state.Stats.TxFrames + int64 frames.Length
            let mutable bytes = 0L
            let mutable vlans = 0L
            let mutable i = 0
            while i < frames.Length do
                bytes <- bytes + int64 frames.[i].Length
                match offloads.[i].VlanTag with
                | Some _ -> vlans <- vlans + 1L
                | None -> ()
                i <- i + 1
            state.Stats.TxBytes <- state.Stats.TxBytes + bytes
            state.Stats.VlanTaggedTx <- state.Stats.VlanTaggedTx + vlans
            R8152Ok buf
        | R8152Err e ->
            state.Stats.TxDrops <- state.Stats.TxDrops + int64 frames.Length
            R8152Err e

let receiveBatch (state: R8152State) (stripFcs: bool) (buf: byte[]) : R8152Result<DecodedRxFrame[]> =
    if state.ResetPending then
        state.Stats.RxDrops <- state.Stats.RxDrops + 1L
        R8152Err ErrInvalidState
    elif not state.EnabledRx then
        state.Stats.RxDrops <- state.Stats.RxDrops + 1L
        R8152Err ErrNotEnabled
    elif not state.Link.LinkUp then
        state.Stats.RxDrops <- state.Stats.RxDrops + 1L
        R8152Err ErrLinkDown
    else
        match decodeRxBatch state.Mtu state.Chip.MaxRxAgg stripFcs buf with
        | R8152Ok decoded ->
            state.Stats.RxBatches <- state.Stats.RxBatches + 1L
            state.Stats.RxFrames <- state.Stats.RxFrames + int64 decoded.Length
            let mutable bytes = 0L
            let mutable vlans = 0L
            let mutable csumErrs = 0L
            let mutable i = 0
            while i < decoded.Length do
                let d = decoded.[i]
                bytes <- bytes + int64 d.Frame.Length
                match d.Desc.VlanTag with
                | Some _ -> vlans <- vlans + 1L
                | None -> ()
                if d.Desc.Csum.IpFail || d.Desc.Csum.TcpFail || d.Desc.Csum.UdpFail then
                    csumErrs <- csumErrs + 1L
                i <- i + 1
            state.Stats.RxBytes <- state.Stats.RxBytes + bytes
            state.Stats.VlanTaggedRx <- state.Stats.VlanTaggedRx + vlans
            state.Stats.CsumErrors <- state.Stats.CsumErrors + csumErrs
            R8152Ok decoded
        | R8152Err ErrRxCrcError ->
            state.Stats.CrcErrors <- state.Stats.CrcErrors + 1L
            state.Stats.RxDrops <- state.Stats.RxDrops + 1L
            R8152Err ErrRxCrcError
        | R8152Err e ->
            state.Stats.MalformedDescs <- state.Stats.MalformedDescs + 1L
            state.Stats.RxDrops <- state.Stats.RxDrops + 1L
            R8152Err e

#if !ACTOR_STANDALONE
// ============================================================================
// Zero-Copy Off-Heap OwnedBuf + NetDev Pipeline (Core Memory Model Showcase)
// ============================================================================
// Packs/unpacks 8-byte-aligned R8152 TX_DESC / RX_DESC batches directly in
// off-heap cleaner-backed OwnedBuf rings (8x16 KiB RX, 4x16 KiB TX) with ZERO
// managed byte[] payload copies. Disposable worker: 192 KiB heap / 24 KiB stack.

let r8152WorkerHeapBytes : int64<bytes> = 196608L<bytes>
let r8152WorkerStackBytes : int64<bytes> = 24576L<bytes>
let r8152RxRingDepth = 8
let r8152TxRingDepth = 4
let r8152AggBytes : int<bytes> = 16384<bytes>

let private align8Owned (n: int) : int = (n + 7) &&& ~~~7

/// Pack Ethernet frames (each in an off-heap OwnedBuf) with 8-byte TX_DESC
/// headers directly into off-heap `dstBatch` OwnedBuf (0 managed byte[]!).
let encodeTxBatchOwned
    (mtu: int)
    (maxAgg: int)
    (frames: OwnedBuf.OwnedBuf[])
    (offloads: TxOffload[])
    (dstBatch: OwnedBuf.OwnedBuf)
    : R8152Result<int> =
    let maxFrame = mtu + 18
    let cap = min maxAgg (int (OwnedBuf.length dstBatch))
    if frames.Length = 0 || frames.Length <> offloads.Length || not (OwnedBuf.isAlive dstBatch) then
        R8152Err ErrInvalidLength
    else
        let mutable pos = 0
        let mutable err : R8152Error option = None
        let mutable i = 0
        while i < frames.Length && Option.isNone err do
            let f = frames.[i]
            let flen = int (OwnedBuf.length f)
            if not (OwnedBuf.isAlive f) || flen < 14 || flen > maxFrame then
                err <- Some ErrInvalidLength
            else
                let aligned = align8Owned (TX_DESC_LEN + flen)
                if pos + aligned > cap then
                    err <- Some ErrInvalidLength
                else
                    let opts1 = TX_FS ||| TX_LS ||| (uint32 flen &&& TX_LEN_MASK)
                    let mutable opts2 = 0u
                    match offloads.[i].VlanTag with
                    | Some tci -> opts2 <- opts2 ||| TX_VLAN_TAG ||| uint32 (tci &&& 0xFFFFus)
                    | None -> ()
                    OwnedBuf.wr32 dstBatch (pos * 1<bytes>) (int opts1)
                    OwnedBuf.wr32 dstBatch ((pos + 4) * 1<bytes>) (int opts2)
                    OwnedBuf.copyBetween dstBatch ((pos + TX_DESC_LEN) * 1<bytes>) f 0<bytes> (flen * 1<bytes>) |> ignore
                    pos <- pos + aligned
            i <- i + 1
        match err with
        | Some e -> R8152Err e
        | None -> R8152Ok pos

/// Decode an aggregated RX_DESC batch directly in off-heap `rxBuf` OwnedBuf into
/// zero-copy `OwnedBuf.slice` views (0 managed byte[] allocations, 0 payload copies!).
let decodeRxBatchOwned
    (mtu: int)
    (maxAgg: int)
    (stripFcs: bool)
    (rxBuf: OwnedBuf.OwnedBuf)
    (rxLen: int)
    : R8152Result<(RxDesc * OwnedBuf.OwnedBuf)[]> =
    let maxFrame = mtu + 22
    let avail = int (OwnedBuf.length rxBuf)
    if not (OwnedBuf.isAlive rxBuf) || rxLen < RX_DESC_LEN || rxLen > avail || rxLen > maxAgg then
        R8152Err ErrInvalidLength
    else
        let results = Array.zeroCreate<(RxDesc * OwnedBuf.OwnedBuf) option> 32
        let mutable count = 0
        let mutable pos = 0
        let mutable err : R8152Error option = None
        while pos + RX_DESC_LEN <= rxLen && count < results.Length && Option.isNone err do
            let o1 = uint32 (OwnedBuf.rd32 rxBuf (pos * 1<bytes>))
            let o2 = uint32 (OwnedBuf.rd32 rxBuf ((pos + 4) * 1<bytes>))
            let o3 = uint32 (OwnedBuf.rd32 rxBuf ((pos + 8) * 1<bytes>))
            let wireLen = int (o1 &&& RX_LEN_MASK)
            if wireLen = 0 then
                pos <- rxLen
            elif wireLen < 14 || wireLen > maxFrame || pos + RX_DESC_LEN + wireLen > rxLen then
                err <- Some ErrInvalidLength
            elif (o1 &&& RX_CRC_ERR) <> 0u then
                err <- Some ErrRxCrcError
            else
                let outLen = if stripFcs && wireLen >= 18 then wireLen - 4 else wireLen
                let desc : RxDesc = {
                    PacketLength = outLen
                    CrcError = false
                    Csum = {
                        Ipv4Ok = (o2 &&& RX_IPV4_CS) <> 0u
                        Ipv6Ok = (o2 &&& RX_IPV6_CS) <> 0u
                        TcpOk = (o2 &&& RX_TCP_CS) <> 0u
                        UdpOk = (o2 &&& RX_UDP_CS) <> 0u
                        IpFail = false; TcpFail = false; UdpFail = false
                    }
                    VlanTag = if (o3 &&& RX_VLAN_TAG) <> 0u then Some (uint16 (o3 &&& RX_VLAN_MASK)) else None
                    Opts1 = o1; Opts2 = o2; Opts3 = o3
                }
                match OwnedBuf.slice ((pos + RX_DESC_LEN) * 1<bytes>) (outLen * 1<bytes>) rxBuf with
                | Ok sub ->
                    results.[count] <- Some (desc, sub)
                    count <- count + 1
                    pos <- pos + align8Owned (RX_DESC_LEN + wireLen)
                | Error _ -> err <- Some ErrInvalidLength
        match err with
        | Some e -> R8152Err e
        | None -> R8152Ok (Array.init count (fun k -> Option.get results.[k]))

/// Copy a zero-copy R8152 RX slice into a NetDev-framed OwnedBuf at `ndHeadroom` (128 B).
let r8152FrameToNetBuf (rxSlice: OwnedBuf.OwnedBuf) : OwnedBuf.OwnedBuf option =
    let len = OwnedBuf.length rxSlice
    if int len <= 0 || int len > 2048 then None
    else
        match OwnedBuf.allocZeroed ((ndHeadroom + int len) * 1<bytes>) with
        | Error _ -> None
        | Ok netBuf ->
            OwnedBuf.wr32 netBuf (ndOffFrame * 1<bytes>) ndHeadroom
            OwnedBuf.wr32 netBuf (ndOffData * 1<bytes>) ndHeadroom
            if OwnedBuf.copyBetween netBuf (ndHeadroom * 1<bytes>) rxSlice 0<bytes> len then Some netBuf
            else None
#endif
