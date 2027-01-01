module UsbCdcNcm

// ============================================================================
// Pure-F# USB CDC-NCM 1.0 (Network Control Model) Ethernet driver core.
//
// Spec basis: USB Communications Class Subclass Specification for Network
// Control Model Devices, Revision 1.0 (Nov 24, 2010), sections 3, 4, 5, 6, 7.
//
// Purity & kernel-compatibility invariants:
//   - ZERO module-level mutable state and ZERO module-level reference arrays;
//     all mutable state lives inside NcmState records created by createState.
//   - ZERO BCL calls beyond System.String(char[]) and plain arrays.
//   - Compiles identically under `dotnet fsi --define:HOST_TEST` and
//     `rbtc --kernel`.
//   - Fail-closed parsing for descriptors, control responses, interrupt
//     notifications, and NTH16/NDP16 frames (bounds, alignment, non-overlap,
//     CRC-32 when NCM1, MTU bounds, sequence tracking).
// ============================================================================

// ============================================================================
// Constants (USB CDC-NCM 1.0)
// ============================================================================

// Standard USB descriptor types
let USB_DESC_CONFIGURATION = 0x02uy
let USB_DESC_STRING = 0x03uy
let USB_DESC_INTERFACE = 0x04uy
let USB_DESC_ENDPOINT = 0x05uy
let USB_DESC_CS_INTERFACE = 0x24uy

// USB endpoint transfer types and direction mask
let USB_EP_DIR_IN = 0x80uy
let USB_EP_TYPE_MASK = 0x03uy
let USB_EP_TYPE_BULK = 0x02uy
let USB_EP_TYPE_INTERRUPT = 0x03uy

// USB setup bmRequestType values
let USB_REQ_TYPE_CLASS_IF_OUT = 0x21uy
let USB_REQ_TYPE_CLASS_IF_IN = 0xA1uy

// CDC-NCM interface class / subclass / protocol codes
let CDC_COMM_CLASS = 0x02uy
let CDC_SUBCLASS_NCM = 0x0Duy
let CDC_DATA_CLASS = 0x0Auy
let CDC_DATA_PROTOCOL_NTB = 0x01uy

// CDC functional descriptor subtypes (bDescriptorType = 0x24)
let CDC_FD_HEADER = 0x00uy
let CDC_FD_UNION = 0x06uy
let CDC_FD_ETHERNET = 0x0Fuy
let CDC_FD_NCM = 0x1Auy

let NCM_VERSION_1_0 = 0x0100us

// NCM Functional Descriptor bmNetworkCapabilities bits (Table 5-2)
let NCM_CAP_PACKET_FILTER = 0x01uy
let NCM_CAP_NET_ADDRESS = 0x02uy
let NCM_CAP_ENCAP_CMD = 0x04uy
let NCM_CAP_MAX_DATAGRAM = 0x08uy
let NCM_CAP_CRC_MODE = 0x10uy
let NCM_CAP_NTB_INPUT_SIZE = 0x20uy

// CDC-NCM class-specific control requests (Table 6-2)
let REQ_SET_ETHERNET_PACKET_FILTER = 0x43uy
let REQ_GET_NTB_PARAMETERS = 0x80uy
let REQ_GET_NTB_FORMAT = 0x83uy
let REQ_SET_NTB_FORMAT = 0x84uy
let REQ_SET_NTB_INPUT_SIZE = 0x86uy
let REQ_GET_CRC_MODE = 0x89uy
let REQ_SET_CRC_MODE = 0x8Auy

// Ethernet packet filter bitmap bits (CDC-ECM Table 62 / CDC-NCM 6.2.1)
let ETH_FILTER_PROMISCUOUS = 0x0001us
let ETH_FILTER_ALL_MULTICAST = 0x0002us
let ETH_FILTER_DIRECTED = 0x0004us
let ETH_FILTER_BROADCAST = 0x0008us
let ETH_FILTER_MULTICAST = 0x0010us
let ETH_FILTER_VALID_MASK = 0x001Fus

// CDC interrupt notification codes (Table 6-1)
let NOTIF_NETWORK_CONNECTION = 0x00uy
let NOTIF_CONNECTION_SPEED_CHANGE = 0x2Auy

// NTH16 / NDP16 signatures (little-endian 4-byte ASCII)
let NTH16_SIG = 0x484D434Eu      // "NCMH"
let NDP16_SIG_NOCRC = 0x304D434Eu // "NCM0"
let NDP16_SIG_CRC32 = 0x314D434Eu // "NCM1"

let NTH16_HEADER_LEN = 12
let NDP16_HEADER_LEN = 8
let NDP16_ENTRY_LEN = 4
let NDP16_MIN_LEN = 16            // 8-byte header + >=1 entry + 4-byte terminator
let NTB_PARAMS_LEN = 28
let NTB_MIN_SIZE = 2048u          // CDC-NCM 1.0 Table 6-3 minimum
let NTB16_MAX_SIZE = 65535u       // wBlockLength is uint16
let ETH_HDR_LEN = 14
let DEFAULT_MAX_SEGMENT_SIZE = 1514
let CRC32_LEN = 4

// ============================================================================
// Result & error types
// ============================================================================

type NcmError =
    | ErrBufferTooShort
    | ErrInvalidDescriptor
    | ErrMissingInterface
    | ErrMissingEndpoint
    | ErrMissingFunctionalDesc
    | ErrUnsupportedVersion
    | ErrInvalidMac
    | ErrInvalidSetup
    | ErrInvalidParameter
    | ErrInvalidResponse
    | ErrUnsupportedCapability
    | ErrInvalidNotification
    | ErrBadNthSignature
    | ErrBadNthHeaderLength
    | ErrBadBlockLength
    | ErrBadNdpAlignment
    | ErrBadNdpSignature
    | ErrBadNdpLength
    | ErrBadNdpChain
    | ErrNdpOverlap
    | ErrBadDatagramEntry
    | ErrDatagramOutOfBounds
    | ErrDatagramOverlap
    | ErrDatagramLength
    | ErrTooManyDatagrams
    | ErrNoDatagrams
    | ErrNtbTooLarge
    | ErrMissingCrc
    | ErrBadCrc
    | ErrLinkDown

type NcmResult<'T> =
    | NcmOk of 'T
    | NcmErr of NcmError

// ============================================================================
// Public protocol types
// ============================================================================

type NcmEndpoint =
    { Address: byte
      Attributes: byte
      MaxPacketSize: uint16
      Interval: byte }

type NcmInterfaceDesc =
    { Number: byte
      AltSetting: byte
      NumEndpoints: byte
      InterfaceClass: byte
      InterfaceSubClass: byte
      InterfaceProtocol: byte
      InterfaceStringIdx: byte }

type CdcUnionDesc =
    { ControlInterface: byte
      SubordinateInterface: byte }

type CdcEthernetDesc =
    { MacStringIndex: byte
      EthernetStatistics: uint32
      MaxSegmentSize: uint16
      NumberMcFilters: uint16
      NumberPowerFilters: byte }

type CdcNcmDesc =
    { BcdNcmVersion: uint16
      Capabilities: byte }

type NcmDescriptors =
    { BcdCdc: uint16
      ControlInterface: NcmInterfaceDesc
      DataIdleInterface: NcmInterfaceDesc option
      DataInterface: NcmInterfaceDesc
      Union: CdcUnionDesc
      EthernetFunc: CdcEthernetDesc
      NcmFunc: CdcNcmDesc
      InterruptInEp: NcmEndpoint
      BulkInEp: NcmEndpoint
      BulkOutEp: NcmEndpoint }

type UsbSetupPacket =
    { RequestType: byte
      Request: byte
      Value: uint16
      Index: uint16
      Length: uint16 }

type NtbFormat =
    | Ntb16
    | Ntb32

type CrcMode =
    | CrcNone
    | Crc32

type NtbParameters =
    { FormatsSupported: uint16
      NtbInMaxSize: uint32
      NdpInDivisor: uint16
      NdpInPayloadRemainder: uint16
      NdpInAlignment: uint16
      NtbOutMaxSize: uint32
      NdpOutDivisor: uint16
      NdpOutPayloadRemainder: uint16
      NdpOutAlignment: uint16
      NtbOutMaxDatagrams: uint16 }

type NcmNotification =
    | NetworkConnection of connected: bool
    | ConnectionSpeedChange of downBps: uint32 * upBps: uint32

type DecodedNtb16 =
    { Sequence: uint16
      BlockLength: int
      UsedCrc: bool
      Frames: byte[][] }

type NcmStats =
    { mutable RxFrames: int64
      mutable TxFrames: int64
      mutable RxBytes: int64
      mutable TxBytes: int64
      mutable RxDrops: int64
      mutable TxDrops: int64
      mutable MalformedNtbs: int64
      mutable CrcErrors: int64
      mutable RxSeqGaps: int64
      mutable RxSeqOutOfOrder: int64
      mutable RxNtbs: int64
      mutable TxNtbs: int64 }

type NcmState =
    { Descriptors: NcmDescriptors
      MacAddress: byte[]
      NtbParams: NtbParameters
      mutable NtbFormat: NtbFormat
      mutable CrcMode: CrcMode
      mutable PacketFilter: uint16
      mutable MaxSegmentSize: int
      mutable TxSequence: uint16
      mutable RxSequence: uint16
      mutable RxSeqInitialized: bool
      mutable LinkUp: bool
      mutable DownBps: uint32
      mutable UpBps: uint32
      mutable LinkFlaps: int64
      Stats: NcmStats }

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

let private isPowerOfTwo (n: int) : bool =
    n > 0 && (n &&& (n - 1)) = 0

let private alignUp (offset: int) (align: int) : int =
    let mask = align - 1
    (offset + mask) &&& (~~~mask)

let private alignDivisorRemainder (offset: int) (divisor: int) (remainder: int) : int =
    let r = offset % divisor
    let pad = (remainder - r + divisor) % divisor
    offset + pad

let private rangesOverlap (aStart: int) (aLen: int) (bStart: int) (bLen: int) : bool =
    aStart < bStart + bLen && bStart < aStart + aLen

// Pure bitwise IEEE 802.3 CRC-32 (reflected polynomial 0xEDB88320u).
// Zero module-level tables or BCL calls.
let crc32Slice (buf: byte[]) (off: int) (len: int) : uint32 =
    let mutable crc = 0xFFFFFFFFu
    let mutable i = 0
    while i < len do
        crc <- crc ^^^ uint32 (int buf.[off + i] &&& 0xFF)
        let mutable bit = 0
        while bit < 8 do
            if (crc &&& 1u) <> 0u then
                crc <- (crc >>> 1) ^^^ 0xEDB88320u
            else
                crc <- crc >>> 1
            bit <- bit + 1
        i <- i + 1
    crc ^^^ 0xFFFFFFFFu

let crc32 (buf: byte[]) : uint32 =
    crc32Slice buf 0 buf.Length

// ============================================================================
// MAC address parsing & formatting
// ============================================================================

let private hexVal (c: char) : int =
    if c >= '0' && c <= '9' then int c - int '0'
    elif c >= 'a' && c <= 'f' then 10 + (int c - int 'a')
    elif c >= 'A' && c <= 'F' then 10 + (int c - int 'A')
    else -1

let private hexChar (n: int) : char =
    let v = n &&& 0xF
    if v < 10 then char (int '0' + v)
    else char (int 'A' + (v - 10))

let parseMacHex (s: string) : NcmResult<byte[]> =
    let n = s.Length
    if n = 12 then
        let mac = Array.zeroCreate<byte> 6
        let mutable ok = true
        let mutable i = 0
        while i < 6 && ok do
            let hi = hexVal s.[i * 2]
            let lo = hexVal s.[i * 2 + 1]
            if hi < 0 || lo < 0 then
                ok <- false
            else
                mac.[i] <- byte ((hi <<< 4) ||| lo)
            i <- i + 1
        if ok then NcmOk mac else NcmErr ErrInvalidMac
    elif n = 17 then
        let sep = s.[2]
        if sep <> ':' && sep <> '-' then
            NcmErr ErrInvalidMac
        else
            let mac = Array.zeroCreate<byte> 6
            let mutable ok = true
            let mutable i = 0
            while i < 6 && ok do
                let pos = i * 3
                if i > 0 && s.[pos - 1] <> sep then
                    ok <- false
                else
                    let hi = hexVal s.[pos]
                    let lo = hexVal s.[pos + 1]
                    if hi < 0 || lo < 0 then
                        ok <- false
                    else
                        mac.[i] <- byte ((hi <<< 4) ||| lo)
                i <- i + 1
            if ok then NcmOk mac else NcmErr ErrInvalidMac
    else
        NcmErr ErrInvalidMac

// Parse a USB UTF-16LE string descriptor holding a 12-hex-digit MAC address.
let parseUsbStringDescriptorMac (desc: byte[]) : NcmResult<byte[]> =
    if desc.Length < 2 then
        NcmErr ErrBufferTooShort
    else
        let bLen = int desc.[0]
        if bLen <> desc.Length || desc.[1] <> USB_DESC_STRING || bLen < 26 || (bLen % 2) <> 0 then
            NcmErr ErrInvalidMac
        else
            let charCount = (bLen - 2) / 2
            let chars = Array.zeroCreate<char> charCount
            let mutable ok = true
            let mutable i = 0
            while i < charCount && ok do
                let lo = int desc.[2 + i * 2] &&& 0xFF
                let hi = int desc.[3 + i * 2] &&& 0xFF
                if hi <> 0 then
                    ok <- false
                else
                    chars.[i] <- char lo
                i <- i + 1
            if ok then
                parseMacHex (System.String(chars))
            else
                NcmErr ErrInvalidMac

let formatMac (mac: byte[]) : string =
    if mac.Length <> 6 then
        ""
    else
        let chars = Array.zeroCreate<char> 17
        let mutable i = 0
        while i < 6 do
            let pos = i * 3
            let b = int mac.[i] &&& 0xFF
            chars.[pos] <- hexChar (b >>> 4)
            chars.[pos + 1] <- hexChar b
            if i < 5 then
                chars.[pos + 2] <- ':'
            i <- i + 1
        System.String(chars)

let isValidUnicastMac (mac: byte[]) : bool =
    if mac.Length <> 6 then
        false
    elif (mac.[0] &&& 0x01uy) <> 0uy then
        false
    else
        let mutable nonZero = false
        let mutable i = 0
        while i < 6 do
            if mac.[i] <> 0uy then nonZero <- true
            i <- i + 1
        nonZero

// ============================================================================
// USB Descriptor parsing
// ============================================================================

type private DataCandidate =
    { Iface: NcmInterfaceDesc
      mutable BulkIn: NcmEndpoint option
      mutable BulkOut: NcmEndpoint option }

let parseConfigurationDescriptor (buf: byte[]) : NcmResult<NcmDescriptors> =
    if buf.Length < 2 then
        NcmErr ErrBufferTooShort
    else
        let firstLen = int buf.[0]
        let firstType = buf.[1]
        let mutable off = 0
        let mutable limit = buf.Length
        let mutable headerOk = true

        if firstType = USB_DESC_CONFIGURATION then
            if buf.Length < 9 || firstLen < 9 then
                headerOk <- false
            else
                let totalLen = int (readU16Le buf 2)
                if totalLen < firstLen || totalLen > buf.Length then
                    headerOk <- false
                else
                    off <- firstLen
                    limit <- totalLen
        elif firstType <> USB_DESC_INTERFACE then
            headerOk <- false

        if not headerOk then
            NcmErr ErrInvalidDescriptor
        else
            let maxCandidates = 16
            let dataCandidates = Array.zeroCreate<DataCandidate option> maxCandidates
            let mutable dataCount = 0

            let mutable bcdCdc = 0us
            let mutable commIface: NcmInterfaceDesc option = None
            let mutable unionDesc: CdcUnionDesc option = None
            let mutable ethDesc: CdcEthernetDesc option = None
            let mutable ncmDesc: CdcNcmDesc option = None
            let mutable intrInEp: NcmEndpoint option = None

            let mutable inComm = false
            let mutable currentDataIdx = -1
            let mutable err: NcmError option = None

            while off < limit && err.IsNone do
                if limit - off < 2 then
                    err <- Some ErrBufferTooShort
                else
                    let bLen = int buf.[off]
                    let bType = buf.[off + 1]
                    if bLen < 2 || bLen > limit - off then
                        err <- Some ErrInvalidDescriptor
                    elif bType = USB_DESC_INTERFACE then
                        if bLen < 9 then
                            err <- Some ErrInvalidDescriptor
                        else
                            let iface =
                                { Number = buf.[off + 2]
                                  AltSetting = buf.[off + 3]
                                  NumEndpoints = buf.[off + 4]
                                  InterfaceClass = buf.[off + 5]
                                  InterfaceSubClass = buf.[off + 6]
                                  InterfaceProtocol = buf.[off + 7]
                                  InterfaceStringIdx = buf.[off + 8] }
                            inComm <- false
                            currentDataIdx <- -1
                            if iface.InterfaceClass = CDC_COMM_CLASS && iface.InterfaceSubClass = CDC_SUBCLASS_NCM then
                                if commIface.IsSome then
                                    err <- Some ErrInvalidDescriptor
                                elif iface.AltSetting = 0uy then
                                    commIface <- Some iface
                                    inComm <- true
                            elif iface.InterfaceClass = CDC_DATA_CLASS && iface.InterfaceProtocol = CDC_DATA_PROTOCOL_NTB then
                                if dataCount >= maxCandidates then
                                    err <- Some ErrInvalidDescriptor
                                else
                                    dataCandidates.[dataCount] <-
                                        Some { Iface = iface; BulkIn = None; BulkOut = None }
                                    currentDataIdx <- dataCount
                                    dataCount <- dataCount + 1
                    elif bType = USB_DESC_CS_INTERFACE && inComm then
                        if bLen < 3 then
                            err <- Some ErrInvalidDescriptor
                        else
                            let sub = buf.[off + 2]
                            if sub = CDC_FD_HEADER then
                                if bLen < 5 then
                                    err <- Some ErrInvalidDescriptor
                                else
                                    bcdCdc <- readU16Le buf (off + 3)
                            elif sub = CDC_FD_UNION then
                                if bLen < 5 then
                                    err <- Some ErrInvalidDescriptor
                                elif unionDesc.IsSome then
                                    err <- Some ErrInvalidDescriptor
                                else
                                    unionDesc <-
                                        Some { ControlInterface = buf.[off + 3]
                                               SubordinateInterface = buf.[off + 4] }
                            elif sub = CDC_FD_ETHERNET then
                                if bLen <> 13 then
                                    err <- Some ErrInvalidDescriptor
                                elif ethDesc.IsSome then
                                    err <- Some ErrInvalidDescriptor
                                else
                                    ethDesc <-
                                        Some { MacStringIndex = buf.[off + 3]
                                               EthernetStatistics = readU32Le buf (off + 4)
                                               MaxSegmentSize = readU16Le buf (off + 8)
                                               NumberMcFilters = readU16Le buf (off + 10)
                                               NumberPowerFilters = buf.[off + 12] }
                            elif sub = CDC_FD_NCM then
                                if bLen <> 6 then
                                    err <- Some ErrInvalidDescriptor
                                elif ncmDesc.IsSome then
                                    err <- Some ErrInvalidDescriptor
                                else
                                    ncmDesc <-
                                        Some { BcdNcmVersion = readU16Le buf (off + 3)
                                               Capabilities = buf.[off + 5] }
                    elif bType = USB_DESC_ENDPOINT then
                        if bLen < 7 then
                            err <- Some ErrInvalidDescriptor
                        else
                            let ep =
                                { Address = buf.[off + 2]
                                  Attributes = buf.[off + 3]
                                  MaxPacketSize = readU16Le buf (off + 4)
                                  Interval = buf.[off + 6] }
                            let epType = ep.Attributes &&& USB_EP_TYPE_MASK
                            let isIn = (ep.Address &&& USB_EP_DIR_IN) <> 0uy
                            if inComm && epType = USB_EP_TYPE_INTERRUPT && isIn then
                                if intrInEp.IsNone then
                                    intrInEp <- Some ep
                            elif currentDataIdx >= 0 && epType = USB_EP_TYPE_BULK then
                                match dataCandidates.[currentDataIdx] with
                                | Some cand when cand.Iface.AltSetting <> 0uy ->
                                    if isIn && cand.BulkIn.IsNone then
                                        cand.BulkIn <- Some ep
                                    elif (not isIn) && cand.BulkOut.IsNone then
                                        cand.BulkOut <- Some ep
                                | _ -> ()
                    off <- off + bLen

            match err with
            | Some e -> NcmErr e
            | None ->
                match commIface, unionDesc, ethDesc, ncmDesc, intrInEp with
                | None, _, _, _, _ -> NcmErr ErrMissingInterface
                | _, None, _, _, _ -> NcmErr ErrMissingFunctionalDesc
                | _, _, None, _, _ -> NcmErr ErrMissingFunctionalDesc
                | _, _, _, None, _ -> NcmErr ErrMissingFunctionalDesc
                | _, _, _, _, None -> NcmErr ErrMissingEndpoint
                | Some comm, Some u, Some eth, Some ncm, Some intr ->
                    if ncm.BcdNcmVersion <> NCM_VERSION_1_0 then
                        NcmErr ErrUnsupportedVersion
                    elif u.ControlInterface <> comm.Number then
                        NcmErr ErrInvalidDescriptor
                    elif eth.MaxSegmentSize < 60us then
                        NcmErr ErrInvalidDescriptor
                    else
                        let mutable idleIface: NcmInterfaceDesc option = None
                        let mutable activeCand: DataCandidate option = None
                        let mutable i = 0
                        while i < dataCount do
                            match dataCandidates.[i] with
                            | Some cand when cand.Iface.Number = u.SubordinateInterface ->
                                if cand.Iface.AltSetting = 0uy && idleIface.IsNone then
                                    idleIface <- Some cand.Iface
                                elif cand.Iface.AltSetting <> 0uy && activeCand.IsNone &&
                                     cand.BulkIn.IsSome && cand.BulkOut.IsSome then
                                    activeCand <- Some cand
                            | _ -> ()
                            i <- i + 1
                        match activeCand with
                        | None -> NcmErr ErrMissingEndpoint
                        | Some act ->
                            match act.BulkIn, act.BulkOut with
                            | Some bi, Some bo ->
                                NcmOk
                                    { BcdCdc = bcdCdc
                                      ControlInterface = comm
                                      DataIdleInterface = idleIface
                                      DataInterface = act.Iface
                                      Union = u
                                      EthernetFunc = eth
                                      NcmFunc = ncm
                                      InterruptInEp = intr
                                      BulkInEp = bi
                                      BulkOutEp = bo }
                            | _ -> NcmErr ErrMissingEndpoint

// ============================================================================
// Control requests: Setup packets, NTB parameters, format, filter, CRC mode
// ============================================================================

let encodeSetupPacket (s: UsbSetupPacket) : byte[] =
    let buf = Array.zeroCreate<byte> 8
    buf.[0] <- s.RequestType
    buf.[1] <- s.Request
    writeU16Le buf 2 s.Value
    writeU16Le buf 4 s.Index
    writeU16Le buf 6 s.Length
    buf

let decodeSetupPacket (buf: byte[]) : NcmResult<UsbSetupPacket> =
    if buf.Length <> 8 then
        NcmErr ErrInvalidSetup
    else
        NcmOk
            { RequestType = buf.[0]
              Request = buf.[1]
              Value = readU16Le buf 2
              Index = readU16Le buf 4
              Length = readU16Le buf 6 }

let makeGetNtbParameters (ifNum: uint16) : UsbSetupPacket =
    { RequestType = USB_REQ_TYPE_CLASS_IF_IN
      Request = REQ_GET_NTB_PARAMETERS
      Value = 0us
      Index = ifNum
      Length = uint16 NTB_PARAMS_LEN }

let validateNtbParameters (p: NtbParameters) : bool =
    let ntb16Supported = (p.FormatsSupported &&& 0x0001us) <> 0us
    let inDiv = int p.NdpInDivisor
    let inRem = int p.NdpInPayloadRemainder
    let inAlign = int p.NdpInAlignment
    let outDiv = int p.NdpOutDivisor
    let outRem = int p.NdpOutPayloadRemainder
    let outAlign = int p.NdpOutAlignment
    ntb16Supported &&
    p.NtbInMaxSize >= NTB_MIN_SIZE &&
    p.NtbOutMaxSize >= NTB_MIN_SIZE &&
    inDiv >= 4 && isPowerOfTwo inDiv && uint32 inDiv < p.NtbInMaxSize &&
    inRem < inDiv &&
    inAlign >= 4 && inAlign <= 32768 && isPowerOfTwo inAlign &&
    outDiv >= 4 && isPowerOfTwo outDiv && uint32 outDiv < p.NtbOutMaxSize &&
    outRem < outDiv &&
    outAlign >= 4 && outAlign <= 32768 && isPowerOfTwo outAlign

let encodeNtbParameters (p: NtbParameters) : byte[] =
    let buf = Array.zeroCreate<byte> NTB_PARAMS_LEN
    writeU16Le buf 0 (uint16 NTB_PARAMS_LEN)
    writeU16Le buf 2 p.FormatsSupported
    writeU32Le buf 4 p.NtbInMaxSize
    writeU16Le buf 8 p.NdpInDivisor
    writeU16Le buf 10 p.NdpInPayloadRemainder
    writeU16Le buf 12 p.NdpInAlignment
    writeU16Le buf 14 0us // reserved
    writeU32Le buf 16 p.NtbOutMaxSize
    writeU16Le buf 20 p.NdpOutDivisor
    writeU16Le buf 22 p.NdpOutPayloadRemainder
    writeU16Le buf 24 p.NdpOutAlignment
    writeU16Le buf 26 p.NtbOutMaxDatagrams
    buf

let parseNtbParameters (buf: byte[]) : NcmResult<NtbParameters> =
    if buf.Length < NTB_PARAMS_LEN then
        NcmErr ErrBufferTooShort
    elif buf.Length <> NTB_PARAMS_LEN then
        NcmErr ErrInvalidResponse
    else
        let wLen = int (readU16Le buf 0)
        if wLen <> NTB_PARAMS_LEN then
            NcmErr ErrInvalidResponse
        else
            let p =
                { FormatsSupported = readU16Le buf 2
                  NtbInMaxSize = readU32Le buf 4
                  NdpInDivisor = readU16Le buf 8
                  NdpInPayloadRemainder = readU16Le buf 10
                  NdpInAlignment = readU16Le buf 12
                  NtbOutMaxSize = readU32Le buf 16
                  NdpOutDivisor = readU16Le buf 20
                  NdpOutPayloadRemainder = readU16Le buf 22
                  NdpOutAlignment = readU16Le buf 24
                  NtbOutMaxDatagrams = readU16Le buf 26 }
            if validateNtbParameters p then NcmOk p else NcmErr ErrInvalidParameter

let makeSetNtbInputSize (ifNum: uint16) (dwNtbInMaxSize: uint32) (maxDatagrams: uint16 option) : NcmResult<UsbSetupPacket * byte[]> =
    if dwNtbInMaxSize < NTB_MIN_SIZE then
        NcmErr ErrInvalidParameter
    else
        match maxDatagrams with
        | None ->
            let payload = Array.zeroCreate<byte> 4
            writeU32Le payload 0 dwNtbInMaxSize
            let setup =
                { RequestType = USB_REQ_TYPE_CLASS_IF_OUT
                  Request = REQ_SET_NTB_INPUT_SIZE
                  Value = 0us
                  Index = ifNum
                  Length = 4us }
            NcmOk (setup, payload)
        | Some maxDg ->
            let payload = Array.zeroCreate<byte> 8
            writeU32Le payload 0 dwNtbInMaxSize
            writeU16Le payload 4 maxDg
            writeU16Le payload 6 0us
            let setup =
                { RequestType = USB_REQ_TYPE_CLASS_IF_OUT
                  Request = REQ_SET_NTB_INPUT_SIZE
                  Value = 0us
                  Index = ifNum
                  Length = 8us }
            NcmOk (setup, payload)

let parseNtbInputSize (buf: byte[]) : NcmResult<uint32 * uint16> =
    if buf.Length <> 4 && buf.Length <> 8 then
        NcmErr ErrInvalidResponse
    else
        let maxSize = readU32Le buf 0
        if maxSize < NTB_MIN_SIZE then
            NcmErr ErrInvalidParameter
        elif buf.Length = 4 then
            NcmOk (maxSize, 0us)
        else
            let maxDg = readU16Le buf 4
            let reserved = readU16Le buf 6
            if reserved <> 0us then
                NcmErr ErrInvalidResponse
            else
                NcmOk (maxSize, maxDg)

let makeGetNtbFormat (ifNum: uint16) : UsbSetupPacket =
    { RequestType = USB_REQ_TYPE_CLASS_IF_IN
      Request = REQ_GET_NTB_FORMAT
      Value = 0us
      Index = ifNum
      Length = 2us }

let encodeNtbFormat (fmt: NtbFormat) : byte[] =
    let buf = Array.zeroCreate<byte> 2
    match fmt with
    | Ntb16 -> writeU16Le buf 0 0us
    | Ntb32 -> writeU16Le buf 0 1us
    buf

let parseNtbFormat (buf: byte[]) : NcmResult<NtbFormat> =
    if buf.Length <> 2 then
        NcmErr ErrInvalidResponse
    else
        match readU16Le buf 0 with
        | 0us -> NcmOk Ntb16
        | 1us -> NcmOk Ntb32
        | _ -> NcmErr ErrInvalidResponse

let makeSetNtbFormat (ifNum: uint16) (fmt: NtbFormat) : UsbSetupPacket =
    let value =
        match fmt with
        | Ntb16 -> 0us
        | Ntb32 -> 1us
    { RequestType = USB_REQ_TYPE_CLASS_IF_OUT
      Request = REQ_SET_NTB_FORMAT
      Value = value
      Index = ifNum
      Length = 0us }

let makeSetEthernetPacketFilter (ifNum: uint16) (filterMask: uint16) : NcmResult<UsbSetupPacket> =
    if (filterMask &&& (~~~ETH_FILTER_VALID_MASK)) <> 0us then
        NcmErr ErrInvalidParameter
    else
        NcmOk
            { RequestType = USB_REQ_TYPE_CLASS_IF_OUT
              Request = REQ_SET_ETHERNET_PACKET_FILTER
              Value = filterMask
              Index = ifNum
              Length = 0us }

let makeGetCrcMode (ifNum: uint16) : UsbSetupPacket =
    { RequestType = USB_REQ_TYPE_CLASS_IF_IN
      Request = REQ_GET_CRC_MODE
      Value = 0us
      Index = ifNum
      Length = 2us }

let encodeCrcMode (mode: CrcMode) : byte[] =
    let buf = Array.zeroCreate<byte> 2
    match mode with
    | CrcNone -> writeU16Le buf 0 0us
    | Crc32 -> writeU16Le buf 0 1us
    buf

let parseCrcMode (buf: byte[]) : NcmResult<CrcMode> =
    if buf.Length <> 2 then
        NcmErr ErrInvalidResponse
    else
        match readU16Le buf 0 with
        | 0us -> NcmOk CrcNone
        | 1us -> NcmOk Crc32
        | _ -> NcmErr ErrInvalidResponse

let makeSetCrcMode (ifNum: uint16) (mode: CrcMode) : UsbSetupPacket =
    let value =
        match mode with
        | CrcNone -> 0us
        | Crc32 -> 1us
    { RequestType = USB_REQ_TYPE_CLASS_IF_OUT
      Request = REQ_SET_CRC_MODE
      Value = value
      Index = ifNum
      Length = 0us }

// ============================================================================
// Interrupt notification encoding/decoding
// ============================================================================

let decodeNotification (expectedIfNum: uint16) (buf: byte[]) : NcmResult<NcmNotification> =
    if buf.Length < 8 then
        NcmErr ErrBufferTooShort
    elif buf.[0] <> USB_REQ_TYPE_CLASS_IF_IN then
        NcmErr ErrInvalidNotification
    else
        let code = buf.[1]
        let wValue = readU16Le buf 2
        let wIndex = readU16Le buf 4
        let wLength = int (readU16Le buf 6)
        if wIndex <> expectedIfNum || buf.Length <> 8 + wLength then
            NcmErr ErrInvalidNotification
        elif code = NOTIF_NETWORK_CONNECTION then
            if wLength <> 0 then
                NcmErr ErrInvalidNotification
            elif wValue = 0us then
                NcmOk (NetworkConnection false)
            elif wValue = 1us then
                NcmOk (NetworkConnection true)
            else
                NcmErr ErrInvalidNotification
        elif code = NOTIF_CONNECTION_SPEED_CHANGE then
            if wValue <> 0us || wLength <> 8 then
                NcmErr ErrInvalidNotification
            else
                let downBps = readU32Le buf 8
                let upBps = readU32Le buf 12
                NcmOk (ConnectionSpeedChange (downBps, upBps))
        else
            NcmErr ErrInvalidNotification

// ============================================================================
// NTH16 / NDP16 framing (encodeNtb16 / decodeNtb16)
// ============================================================================

let encodeNtb16
    (sequence: uint16)
    (outParams: NtbParameters)
    (maxSegmentSize: int)
    (useCrc: bool)
    (frames: byte[][])
    : NcmResult<byte[]> =
    if not (validateNtbParameters outParams) then
        NcmErr ErrInvalidParameter
    elif maxSegmentSize < ETH_HDR_LEN then
        NcmErr ErrInvalidParameter
    elif frames.Length = 0 then
        NcmErr ErrNoDatagrams
    elif outParams.NtbOutMaxDatagrams > 0us && frames.Length > int outParams.NtbOutMaxDatagrams then
        NcmErr ErrTooManyDatagrams
    else
        let maxNtb =
            if outParams.NtbOutMaxSize < NTB16_MAX_SIZE then int outParams.NtbOutMaxSize
            else int NTB16_MAX_SIZE
        let ndpAlign = int outParams.NdpOutAlignment
        let divisor = int outParams.NdpOutDivisor
        let remainder = int outParams.NdpOutPayloadRemainder
        let crcExtra = if useCrc then CRC32_LEN else 0

        let ndpOffset = alignUp NTH16_HEADER_LEN ndpAlign
        let ndpLen = NDP16_HEADER_LEN + NDP16_ENTRY_LEN * (frames.Length + 1)

        // First pass: validate frame sizes and compute exact byte offsets.
        let dgOffsets = Array.zeroCreate<int> frames.Length
        let dgLens = Array.zeroCreate<int> frames.Length
        let mutable pos = ndpOffset + ndpLen
        let mutable err: NcmError option = None
        let mutable i = 0
        while i < frames.Length && err.IsNone do
            let f = frames.[i]
            if f.Length < ETH_HDR_LEN || f.Length > maxSegmentSize then
                err <- Some ErrDatagramLength
            else
                let start = alignDivisorRemainder pos divisor remainder
                let wireLen = f.Length + crcExtra
                if start > maxNtb || wireLen > maxNtb - start || wireLen > int NTB16_MAX_SIZE then
                    err <- Some ErrNtbTooLarge
                else
                    dgOffsets.[i] <- start
                    dgLens.[i] <- wireLen
                    pos <- start + wireLen
            i <- i + 1

        match err with
        | Some e -> NcmErr e
        | None ->
            if pos > maxNtb then
                NcmErr ErrNtbTooLarge
            else
                let buf = Array.zeroCreate<byte> pos
                // NTH16 (12 bytes)
                writeU32Le buf 0 NTH16_SIG
                writeU16Le buf 4 (uint16 NTH16_HEADER_LEN)
                writeU16Le buf 6 sequence
                writeU16Le buf 8 (uint16 pos)
                writeU16Le buf 10 (uint16 ndpOffset)

                // NDP16 header + pointer table + terminating null entry
                let ndpSig = if useCrc then NDP16_SIG_CRC32 else NDP16_SIG_NOCRC
                writeU32Le buf ndpOffset ndpSig
                writeU16Le buf (ndpOffset + 4) (uint16 ndpLen)
                writeU16Le buf (ndpOffset + 6) 0us
                let mutable j = 0
                while j < frames.Length do
                    let entryOff = ndpOffset + NDP16_HEADER_LEN + j * NDP16_ENTRY_LEN
                    writeU16Le buf entryOff (uint16 dgOffsets.[j])
                    writeU16Le buf (entryOff + 2) (uint16 dgLens.[j])
                    copyBytes frames.[j] 0 buf dgOffsets.[j] frames.[j].Length
                    if useCrc then
                        let c = crc32 frames.[j]
                        writeU32Le buf (dgOffsets.[j] + frames.[j].Length) c
                    j <- j + 1
                let termOff = ndpOffset + NDP16_HEADER_LEN + frames.Length * NDP16_ENTRY_LEN
                writeU16Le buf termOff 0us
                writeU16Le buf (termOff + 2) 0us
                NcmOk buf

let decodeNtb16
    (ndpAlignment: int)
    (maxSegmentSize: int)
    (requireCrc: bool)
    (buf: byte[])
    : NcmResult<DecodedNtb16> =
    if ndpAlignment < 4 || not (isPowerOfTwo ndpAlignment) || maxSegmentSize < ETH_HDR_LEN then
        NcmErr ErrInvalidParameter
    elif buf.Length < NTH16_HEADER_LEN then
        NcmErr ErrBufferTooShort
    else
        let nthSig = readU32Le buf 0
        if nthSig <> NTH16_SIG then
            NcmErr ErrBadNthSignature
        else
            let hdrLen = int (readU16Le buf 4)
            let seq = readU16Le buf 6
            let blockLen = int (readU16Le buf 8)
            let firstNdp = int (readU16Le buf 10)
            if hdrLen <> NTH16_HEADER_LEN then
                NcmErr ErrBadNthHeaderLength
            elif blockLen < NTH16_HEADER_LEN || blockLen > buf.Length then
                NcmErr ErrBadBlockLength
            elif firstNdp < NTH16_HEADER_LEN || firstNdp >= blockLen then
                NcmErr ErrBadNdpChain
            elif (firstNdp % ndpAlignment) <> 0 then
                NcmErr ErrBadNdpAlignment
            else
                // Pass 1: walk and validate the entire NDP16 chain and collect spans.
                let maxNdps = blockLen / NDP16_MIN_LEN + 1
                let ndpStarts = Array.zeroCreate<int> maxNdps
                let ndpLens = Array.zeroCreate<int> maxNdps
                let ndpHasCrc = Array.zeroCreate<bool> maxNdps
                let mutable ndpCount = 0
                let mutable totalEntriesCap = 0
                let mutable nextNdp = firstNdp
                let mutable err: NcmError option = None

                while nextNdp <> 0 && err.IsNone do
                    if ndpCount >= maxNdps then
                        err <- Some ErrBadNdpChain
                    elif nextNdp < NTH16_HEADER_LEN || nextNdp > blockLen - NDP16_MIN_LEN then
                        err <- Some ErrBadNdpChain
                    elif (nextNdp % ndpAlignment) <> 0 then
                        err <- Some ErrBadNdpAlignment
                    else
                        let nSig = readU32Le buf nextNdp
                        let nLen = int (readU16Le buf (nextNdp + 4))
                        let nNext = int (readU16Le buf (nextNdp + 6))
                        let sigOk, hasCrc =
                            if nSig = NDP16_SIG_NOCRC then true, false
                            elif nSig = NDP16_SIG_CRC32 then true, true
                            else false, false
                        if not sigOk then
                            err <- Some ErrBadNdpSignature
                        elif requireCrc && not hasCrc then
                            err <- Some ErrMissingCrc
                        elif nLen < NDP16_MIN_LEN || (nLen % 4) <> 0 || nLen > blockLen - nextNdp then
                            err <- Some ErrBadNdpLength
                        else
                            // Reject overlap with any previously visited NDP16.
                            let mutable k = 0
                            while k < ndpCount && err.IsNone do
                                if rangesOverlap nextNdp nLen ndpStarts.[k] ndpLens.[k] then
                                    err <- Some ErrNdpOverlap
                                k <- k + 1
                            if err.IsNone then
                                ndpStarts.[ndpCount] <- nextNdp
                                ndpLens.[ndpCount] <- nLen
                                ndpHasCrc.[ndpCount] <- hasCrc
                                ndpCount <- ndpCount + 1
                                totalEntriesCap <- totalEntriesCap + ((nLen - NDP16_HEADER_LEN) / NDP16_ENTRY_LEN)
                                nextNdp <- nNext

                // Pass 2: validate and extract all datagrams across all NDPs.
                match err with
                | Some e -> NcmErr e
                | None ->
                    let dgStarts = Array.zeroCreate<int> totalEntriesCap
                    let dgWireLens = Array.zeroCreate<int> totalEntriesCap
                    let outFrames = Array.zeroCreate<byte[]> totalEntriesCap
                    let mutable dgCount = 0
                    let mutable usedCrc = false
                    let mutable n = 0

                    while n < ndpCount && err.IsNone do
                        let nOff = ndpStarts.[n]
                        let nLen = ndpLens.[n]
                        let hasCrc = ndpHasCrc.[n]
                        if hasCrc then usedCrc <- true
                        let entryCount = (nLen - NDP16_HEADER_LEN) / NDP16_ENTRY_LEN
                        let mutable terminated = false
                        let mutable ndpDatagrams = 0
                        let mutable e = 0

                        while e < entryCount && err.IsNone do
                            let pOff = nOff + NDP16_HEADER_LEN + e * NDP16_ENTRY_LEN
                            let dIdx = int (readU16Le buf pOff)
                            let dLen = int (readU16Le buf (pOff + 2))
                            if terminated then
                                // Trailing bytes after terminator must be zero.
                                if dIdx <> 0 || dLen <> 0 then
                                    err <- Some ErrBadDatagramEntry
                            elif dIdx = 0 && dLen = 0 then
                                terminated <- true
                            elif dIdx = 0 || dLen = 0 then
                                err <- Some ErrBadDatagramEntry
                            elif dIdx < NTH16_HEADER_LEN || dIdx >= blockLen || dLen > blockLen - dIdx then
                                err <- Some ErrDatagramOutOfBounds
                            else
                                // Reject overlap with any NDP16 span.
                                let mutable k = 0
                                while k < ndpCount && err.IsNone do
                                    if rangesOverlap dIdx dLen ndpStarts.[k] ndpLens.[k] then
                                        err <- Some ErrDatagramOverlap
                                    k <- k + 1
                                // Reject overlap with any earlier datagram span.
                                let mutable d = 0
                                while d < dgCount && err.IsNone do
                                    if rangesOverlap dIdx dLen dgStarts.[d] dgWireLens.[d] then
                                        err <- Some ErrDatagramOverlap
                                    d <- d + 1
                                if err.IsNone then
                                    let payloadLen = if hasCrc then dLen - CRC32_LEN else dLen
                                    if payloadLen < ETH_HDR_LEN || payloadLen > maxSegmentSize then
                                        err <- Some ErrDatagramLength
                                    elif hasCrc then
                                        let expectedCrc = readU32Le buf (dIdx + payloadLen)
                                        let actualCrc = crc32Slice buf dIdx payloadLen
                                        if actualCrc <> expectedCrc then
                                            err <- Some ErrBadCrc
                                    if err.IsNone then
                                        let frame = Array.zeroCreate<byte> payloadLen
                                        copyBytes buf dIdx frame 0 payloadLen
                                        dgStarts.[dgCount] <- dIdx
                                        dgWireLens.[dgCount] <- dLen
                                        outFrames.[dgCount] <- frame
                                        dgCount <- dgCount + 1
                                        ndpDatagrams <- ndpDatagrams + 1
                            e <- e + 1

                        if err.IsNone && not terminated then
                            err <- Some ErrBadDatagramEntry
                        elif err.IsNone && ndpDatagrams = 0 then
                            err <- Some ErrNoDatagrams
                        n <- n + 1

                    match err with
                    | Some e -> NcmErr e
                    | None ->
                        if dgCount = 0 then
                            NcmErr ErrNoDatagrams
                        else
                            let frames = Array.init dgCount (fun idx -> outFrames.[idx])
                            NcmOk
                                { Sequence = seq
                                  BlockLength = blockLen
                                  UsedCrc = usedCrc
                                  Frames = frames }

// ============================================================================
// Stateful link & stats machine (all mutable state lives in NcmState)
// ============================================================================

let createState (desc: NcmDescriptors) (mac: byte[]) (ntbParams: NtbParameters) : NcmResult<NcmState> =
    if mac.Length <> 6 then
        NcmErr ErrInvalidMac
    elif not (validateNtbParameters ntbParams) then
        NcmErr ErrInvalidParameter
    else
        let stats =
            { RxFrames = 0L
              TxFrames = 0L
              RxBytes = 0L
              TxBytes = 0L
              RxDrops = 0L
              TxDrops = 0L
              MalformedNtbs = 0L
              CrcErrors = 0L
              RxSeqGaps = 0L
              RxSeqOutOfOrder = 0L
              RxNtbs = 0L
              TxNtbs = 0L }
        let macCopy = Array.init 6 (fun i -> mac.[i])
        let mss =
            let descMss = int desc.EthernetFunc.MaxSegmentSize
            if descMss > 0 then descMss else DEFAULT_MAX_SEGMENT_SIZE
        NcmOk
            { Descriptors = desc
              MacAddress = macCopy
              NtbParams = ntbParams
              NtbFormat = Ntb16
              CrcMode = CrcNone
              PacketFilter = ETH_FILTER_DIRECTED ||| ETH_FILTER_BROADCAST
              MaxSegmentSize = mss
              TxSequence = 0us
              RxSequence = 0us
              RxSeqInitialized = false
              LinkUp = false
              DownBps = 0u
              UpBps = 0u
              LinkFlaps = 0L
              Stats = stats }

let applyNotification (state: NcmState) (notif: NcmNotification) : unit =
    match notif with
    | NetworkConnection connected ->
        if connected then
            state.LinkUp <- true
        else
            if state.LinkUp then
                state.LinkFlaps <- state.LinkFlaps + 1L
            state.LinkUp <- false
            state.DownBps <- 0u
            state.UpBps <- 0u
    | ConnectionSpeedChange (downBps, upBps) ->
        state.DownBps <- downBps
        state.UpBps <- upBps

let applyNotificationBytes (state: NcmState) (buf: byte[]) : NcmResult<NcmNotification> =
    match decodeNotification (uint16 state.Descriptors.ControlInterface.Number) buf with
    | NcmOk n ->
        applyNotification state n
        NcmOk n
    | NcmErr e -> NcmErr e

let setPacketFilter (state: NcmState) (filterMask: uint16) : NcmResult<UsbSetupPacket> =
    if (state.Descriptors.NcmFunc.Capabilities &&& NCM_CAP_PACKET_FILTER) = 0uy then
        NcmErr ErrUnsupportedCapability
    else
        match makeSetEthernetPacketFilter (uint16 state.Descriptors.ControlInterface.Number) filterMask with
        | NcmOk setup ->
            state.PacketFilter <- filterMask
            NcmOk setup
        | NcmErr e -> NcmErr e

let setCrcMode (state: NcmState) (mode: CrcMode) : NcmResult<UsbSetupPacket> =
    match mode with
    | Crc32 when (state.Descriptors.NcmFunc.Capabilities &&& NCM_CAP_CRC_MODE) = 0uy ->
        NcmErr ErrUnsupportedCapability
    | _ ->
        state.CrcMode <- mode
        NcmOk (makeSetCrcMode (uint16 state.Descriptors.ControlInterface.Number) mode)

let setNtbFormat (state: NcmState) (fmt: NtbFormat) : NcmResult<UsbSetupPacket> =
    let supported =
        match fmt with
        | Ntb16 -> (state.NtbParams.FormatsSupported &&& 0x0001us) <> 0us
        | Ntb32 -> (state.NtbParams.FormatsSupported &&& 0x0002us) <> 0us
    if not supported then
        NcmErr ErrUnsupportedCapability
    else
        state.NtbFormat <- fmt
        NcmOk (makeSetNtbFormat (uint16 state.Descriptors.ControlInterface.Number) fmt)

let recordTxDrop (state: NcmState) (count: int64) : unit =
    if count > 0L then
        state.Stats.TxDrops <- state.Stats.TxDrops + count

let recordRxDrop (state: NcmState) (count: int64) : unit =
    if count > 0L then
        state.Stats.RxDrops <- state.Stats.RxDrops + count

let transmitFrames (state: NcmState) (frames: byte[][]) : NcmResult<byte[]> =
    if not state.LinkUp then
        state.Stats.TxDrops <- state.Stats.TxDrops + int64 frames.Length
        NcmErr ErrLinkDown
    else
        let useCrc = (state.CrcMode = Crc32)
        match encodeNtb16 state.TxSequence state.NtbParams state.MaxSegmentSize useCrc frames with
        | NcmOk buf ->
            state.TxSequence <- state.TxSequence + 1us
            state.Stats.TxNtbs <- state.Stats.TxNtbs + 1L
            state.Stats.TxFrames <- state.Stats.TxFrames + int64 frames.Length
            let mutable bytes = 0L
            let mutable i = 0
            while i < frames.Length do
                bytes <- bytes + int64 frames.[i].Length
                i <- i + 1
            state.Stats.TxBytes <- state.Stats.TxBytes + bytes
            NcmOk buf
        | NcmErr e ->
            state.Stats.TxDrops <- state.Stats.TxDrops + int64 frames.Length
            NcmErr e

let receiveNtb16 (state: NcmState) (buf: byte[]) : NcmResult<byte[][]> =
    if not state.LinkUp then
        state.Stats.RxDrops <- state.Stats.RxDrops + 1L
        NcmErr ErrLinkDown
    else
        let requireCrc = (state.CrcMode = Crc32)
        match decodeNtb16 (int state.NtbParams.NdpInAlignment) state.MaxSegmentSize requireCrc buf with
        | NcmOk decoded ->
            if state.RxSeqInitialized then
                let expected = state.RxSequence + 1us
                if decoded.Sequence <> expected then
                    let delta = uint16 (decoded.Sequence - expected)
                    if delta < 32768us then
                        state.Stats.RxSeqGaps <- state.Stats.RxSeqGaps + int64 delta
                    else
                        state.Stats.RxSeqOutOfOrder <- state.Stats.RxSeqOutOfOrder + 1L
            else
                state.RxSeqInitialized <- true
            state.RxSequence <- decoded.Sequence
            state.Stats.RxNtbs <- state.Stats.RxNtbs + 1L
            state.Stats.RxFrames <- state.Stats.RxFrames + int64 decoded.Frames.Length
            let mutable bytes = 0L
            let mutable i = 0
            while i < decoded.Frames.Length do
                bytes <- bytes + int64 decoded.Frames.[i].Length
                i <- i + 1
            state.Stats.RxBytes <- state.Stats.RxBytes + bytes
            NcmOk decoded.Frames
        | NcmErr ErrBadCrc ->
            state.Stats.MalformedNtbs <- state.Stats.MalformedNtbs + 1L
            state.Stats.CrcErrors <- state.Stats.CrcErrors + 1L
            NcmErr ErrBadCrc
        | NcmErr e ->
            state.Stats.MalformedNtbs <- state.Stats.MalformedNtbs + 1L
            NcmErr e

#if !ACTOR_STANDALONE
// ============================================================================
// Zero-Copy Off-Heap OwnedBuf + NetDev Pipeline (Core Memory Model Showcase)
// ============================================================================
// Encodes/decodes NTB16 directly in off-heap cleaner-backed OwnedBuf memory
// using KPtr + int<bytes> offsets with ZERO managed byte[] payload copies.
// Disposable usb-cdc-ncm worker budget: 192 KiB Cheney heap / 24 KiB stack.

let ncmWorkerHeapBytes : int64<bytes> = 196608L<bytes>
let ncmWorkerStackBytes : int64<bytes> = 24576L<bytes>
let ncmMaxBatchDatagrams = 32

let private alignUpOwned (v: int) (align: int) : int =
    if align <= 1 then v
    else
        let rem = v % align
        if rem = 0 then v else v + (align - rem)

let private alignDivOwned (v: int) (divisor: int) (remTarget: int) : int =
    let d = max 1 divisor
    let r = remTarget % d
    let cur = v % d
    if cur <= r then v + (r - cur) else v + (d - cur + r)

/// Encode up to 32 Ethernet frames (each in an off-heap OwnedBuf) directly
/// into off-heap `dstNtb` OwnedBuf as an NTB16 transfer block (0 managed byte[]!).
let encodeNtb16Owned
    (seq: uint16)
    (ntbParams: NtbParameters)
    (maxSeg: int)
    (frames: OwnedBuf.OwnedBuf[])
    (dstNtb: OwnedBuf.OwnedBuf)
    : NcmResult<int> =
    if frames.Length = 0 || frames.Length > ncmMaxBatchDatagrams then
        NcmErr ErrTooManyDatagrams
    elif not (OwnedBuf.isAlive dstNtb) then
        NcmErr ErrBufferTooShort
    else
        let maxOut = min (int ntbParams.NtbOutMaxSize) (int (OwnedBuf.length dstNtb))
        let ndpAlign = max 4 (int ntbParams.NdpOutAlignment)
        let dgDiv = max 1 (int ntbParams.NdpOutDivisor)
        let dgRem = int ntbParams.NdpOutPayloadRemainder
        let ndpPos = alignUpOwned NTH16_HEADER_LEN ndpAlign
        let ndpLen = NDP16_HEADER_LEN + (frames.Length + 1) * NDP16_ENTRY_LEN
        let mutable pos = ndpPos + ndpLen
        let dgOffs = Array.zeroCreate<int> frames.Length
        let dgLens = Array.zeroCreate<int> frames.Length
        let mutable err : NcmError option = None
        let mutable i = 0
        while i < frames.Length && Option.isNone err do
            let f = frames.[i]
            let flen = int (OwnedBuf.length f)
            if not (OwnedBuf.isAlive f) || flen < 14 || flen > maxSeg then
                err <- Some ErrDatagramLength
            else
                pos <- alignDivOwned pos dgDiv dgRem
                if pos + flen > maxOut then
                    err <- Some ErrBadBlockLength
                else
                    dgOffs.[i] <- pos
                    dgLens.[i] <- flen
                    pos <- pos + flen
            i <- i + 1
        match err with
        | Some e -> NcmErr e
        | None ->
            let totalLen = pos
            OwnedBuf.wr32 dstNtb 0<bytes> (int NTH16_SIG)
            OwnedBuf.wr16 dstNtb 4<bytes> NTH16_HEADER_LEN
            OwnedBuf.wr16 dstNtb 6<bytes> (int seq)
            OwnedBuf.wr16 dstNtb 8<bytes> totalLen
            OwnedBuf.wr16 dstNtb 10<bytes> ndpPos
            OwnedBuf.wr32 dstNtb (ndpPos * 1<bytes>) (int NDP16_SIG_NOCRC)
            OwnedBuf.wr16 dstNtb ((ndpPos + 4) * 1<bytes>) ndpLen
            OwnedBuf.wr16 dstNtb ((ndpPos + 6) * 1<bytes>) 0
            let mutable j = 0
            while j < frames.Length do
                let entOff = ndpPos + NDP16_HEADER_LEN + j * NDP16_ENTRY_LEN
                OwnedBuf.wr16 dstNtb (entOff * 1<bytes>) dgOffs.[j]
                OwnedBuf.wr16 dstNtb ((entOff + 2) * 1<bytes>) dgLens.[j]
                OwnedBuf.copyBetween dstNtb (dgOffs.[j] * 1<bytes>) frames.[j] 0<bytes> (dgLens.[j] * 1<bytes>) |> ignore
                j <- j + 1
            let termOff = ndpPos + NDP16_HEADER_LEN + frames.Length * NDP16_ENTRY_LEN
            OwnedBuf.wr16 dstNtb (termOff * 1<bytes>) 0
            OwnedBuf.wr16 dstNtb ((termOff + 2) * 1<bytes>) 0
            NcmOk totalLen

/// Decode an NTB16 transfer block directly from off-heap `ntbBuf` OwnedBuf into
/// zero-copy `OwnedBuf.slice` views (0 managed byte[] allocations, 0 payload copies!).
let decodeNtb16Owned
    (ndpAlign: int)
    (maxSeg: int)
    (ntbBuf: OwnedBuf.OwnedBuf)
    (ntbLen: int)
    : NcmResult<OwnedBuf.OwnedBuf[]> =
    let avail = int (OwnedBuf.length ntbBuf)
    if not (OwnedBuf.isAlive ntbBuf) || ntbLen < NTH16_HEADER_LEN || ntbLen > avail then
        NcmErr ErrBufferTooShort
    else
        let sig32 = uint32 (OwnedBuf.rd32 ntbBuf 0<bytes>)
        let hdrLen = OwnedBuf.rd16 ntbBuf 4<bytes>
        let blkLen = OwnedBuf.rd16 ntbBuf 8<bytes>
        let ndpIdx = OwnedBuf.rd16 ntbBuf 10<bytes>
        if sig32 <> NTH16_SIG then NcmErr ErrBadNthSignature
        elif hdrLen <> NTH16_HEADER_LEN || blkLen < NTH16_HEADER_LEN || blkLen > ntbLen then NcmErr ErrBadBlockLength
        elif ndpIdx < NTH16_HEADER_LEN || ndpIdx + NDP16_HEADER_LEN > blkLen || (ndpAlign > 1 && ndpIdx % ndpAlign <> 0) then
            NcmErr ErrBadNdpAlignment
        else
            let ndpSig = uint32 (OwnedBuf.rd32 ntbBuf (ndpIdx * 1<bytes>))
            let ndpLen = OwnedBuf.rd16 ntbBuf ((ndpIdx + 4) * 1<bytes>)
            if ndpSig <> NDP16_SIG_NOCRC && ndpSig <> NDP16_SIG_CRC32 then
                NcmErr ErrBadNdpSignature
            elif ndpLen < NDP16_HEADER_LEN + NDP16_ENTRY_LEN || ndpIdx + ndpLen > blkLen then
                NcmErr ErrBadNdpLength
            else
                let maxEntries = min ncmMaxBatchDatagrams ((ndpLen - NDP16_HEADER_LEN) / NDP16_ENTRY_LEN)
                let slices = Array.zeroCreate<OwnedBuf.OwnedBuf option> maxEntries
                let mutable count = 0
                let mutable idx = 0
                let mutable done_ = false
                let mutable err : NcmError option = None
                while idx < maxEntries && not done_ && Option.isNone err do
                    let entOff = ndpIdx + NDP16_HEADER_LEN + idx * NDP16_ENTRY_LEN
                    let dOff = OwnedBuf.rd16 ntbBuf (entOff * 1<bytes>)
                    let dLen = OwnedBuf.rd16 ntbBuf ((entOff + 2) * 1<bytes>)
                    if dOff = 0 && dLen = 0 then
                        done_ <- true
                    elif dLen < 14 || dLen > maxSeg || dOff < NTH16_HEADER_LEN || dOff + dLen > blkLen then
                        err <- Some ErrDatagramOutOfBounds
                    else
                        match OwnedBuf.slice (dOff * 1<bytes>) (dLen * 1<bytes>) ntbBuf with
                        | Ok sub ->
                            slices.[count] <- Some sub
                            count <- count + 1
                        | Error _ -> err <- Some ErrDatagramOutOfBounds
                    idx <- idx + 1
                match err with
                | Some e -> NcmErr e
                | None ->
                    let out = Array.init count (fun k -> Option.get slices.[k])
                    NcmOk out

/// Copy a zero-copy RX slice into a NetDev-framed OwnedBuf at `ndHeadroom` (128 B).
let ncmFrameToNetBuf (rxSlice: OwnedBuf.OwnedBuf) : OwnedBuf.OwnedBuf option =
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
