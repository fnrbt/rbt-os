#load "../drivers/network/usb_cdc_ncm.fs"

open UsbCdcNcm

// ============================================================================
// Test harness (zero File.ReadAllText / source-string inspection)
// ============================================================================

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let checkEq (name: string) (expected: 'T) (actual: 'T) =
    if expected = actual then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s (expected %A, got %A)" name expected actual

let checkOk (name: string) (res: NcmResult<'T>) : 'T option =
    match res with
    | NcmOk v ->
        passed <- passed + 1
        Some v
    | NcmErr e ->
        failed <- failed + 1
        printfn "FAIL: %s (unexpected error %A)" name e
        None

let checkErr (name: string) (expected: NcmError) (res: NcmResult<'T>) =
    match res with
    | NcmErr actual when actual = expected ->
        passed <- passed + 1
    | NcmErr actual ->
        failed <- failed + 1
        printfn "FAIL: %s (expected error %A, got %A)" name expected actual
    | NcmOk v ->
        failed <- failed + 1
        printfn "FAIL: %s (expected error %A, got Ok %A)" name expected v

// Local wire helpers for constructing test/fake-device packets independently
let u16le (v: uint16) = [| byte (v &&& 0xFFus); byte ((v >>> 8) &&& 0xFFus) |]
let u32le (v: uint32) =
    [| byte (v &&& 0xFFu)
       byte ((v >>> 8) &&& 0xFFu)
       byte ((v >>> 16) &&& 0xFFu)
       byte ((v >>> 24) &&& 0xFFu) |]
let rdU16Le (b: byte[]) (off: int) =
    uint16 (int b.[off] &&& 0xFF) ||| (uint16 (int b.[off + 1] &&& 0xFF) <<< 8)
let rdU32Le (b: byte[]) (off: int) =
    uint32 (int b.[off] &&& 0xFF)
    ||| (uint32 (int b.[off + 1] &&& 0xFF) <<< 8)
    ||| (uint32 (int b.[off + 2] &&& 0xFF) <<< 16)
    ||| (uint32 (int b.[off + 3] &&& 0xFF) <<< 24)
let wrU16Le (b: byte[]) (off: int) (v: uint16) =
    b.[off] <- byte (v &&& 0xFFus)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFus)
let wrU32Le (b: byte[]) (off: int) (v: uint32) =
    b.[off] <- byte (v &&& 0xFFu)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let mkEthFrame (dstByte: byte) (srcByte: byte) (ethType: uint16) (payloadLen: int) (seed: int) : byte[] =
    let f = Array.zeroCreate<byte> (14 + payloadLen)
    for i = 0 to 5 do
        f.[i] <- dstByte
        f.[6 + i] <- srcByte
    f.[12] <- byte ((ethType >>> 8) &&& 0xFFus)
    f.[13] <- byte (ethType &&& 0xFFus)
    for i = 0 to payloadLen - 1 do
        f.[14 + i] <- byte ((i * 29 + seed) &&& 0xFF)
    f

let mkUsbStringDesc (s: string) : byte[] =
    let b = Array.zeroCreate<byte> (2 + s.Length * 2)
    b.[0] <- byte b.Length
    b.[1] <- USB_DESC_STRING
    for i = 0 to s.Length - 1 do
        let c = int s.[i]
        b.[2 + i * 2] <- byte (c &&& 0xFF)
        b.[3 + i * 2] <- byte ((c >>> 8) &&& 0xFF)
    b

let mkConfigDesc
    (withConfigHeader: bool)
    (commIfNum: byte)
    (dataIfNum: byte)
    (unionCtrl: byte)
    (unionSub: byte)
    (macIdx: byte)
    (maxSegSize: uint16)
    (bcdNcm: uint16)
    (ncmCaps: byte)
    (includeUnion: bool)
    (includeEth: bool)
    (includeNcm: bool)
    (includeIntrEp: bool)
    (includeDataAlt1: bool)
    (dataBeforeComm: bool)
    : byte[] =
    let commBody =
        Array.concat [
            [| 9uy; USB_DESC_INTERFACE; commIfNum; 0uy; (if includeIntrEp then 1uy else 0uy); CDC_COMM_CLASS; CDC_SUBCLASS_NCM; 0uy; 0uy |]
            [| 5uy; USB_DESC_CS_INTERFACE; CDC_FD_HEADER; 0x10uy; 0x01uy |] // CDC 1.10
            (if includeUnion then [| 5uy; USB_DESC_CS_INTERFACE; CDC_FD_UNION; unionCtrl; unionSub |] else [||])
            (if includeEth then
                Array.concat [
                    [| 13uy; USB_DESC_CS_INTERFACE; CDC_FD_ETHERNET; macIdx |]
                    u32le 0u
                    u16le maxSegSize
                    u16le 0us
                    [| 0uy |]
                ]
             else [||])
            (if includeNcm then
                Array.concat [
                    [| 6uy; USB_DESC_CS_INTERFACE; CDC_FD_NCM |]
                    u16le bcdNcm
                    [| ncmCaps |]
                ]
             else [||])
            (if includeIntrEp then
                Array.concat [
                    [| 7uy; USB_DESC_ENDPOINT; 0x81uy; USB_EP_TYPE_INTERRUPT |]
                    u16le 16us
                    [| 9uy |]
                ]
             else [||])
        ]
    let dataBody =
        Array.concat [
            [| 9uy; USB_DESC_INTERFACE; dataIfNum; 0uy; 0uy; CDC_DATA_CLASS; 0uy; CDC_DATA_PROTOCOL_NTB; 0uy |]
            (if includeDataAlt1 then
                Array.concat [
                    [| 9uy; USB_DESC_INTERFACE; dataIfNum; 1uy; 2uy; CDC_DATA_CLASS; 0uy; CDC_DATA_PROTOCOL_NTB; 0uy |]
                    [| 7uy; USB_DESC_ENDPOINT; 0x82uy; USB_EP_TYPE_BULK |]
                    u16le 512us
                    [| 0uy |]
                    [| 7uy; USB_DESC_ENDPOINT; 0x02uy; USB_EP_TYPE_BULK |]
                    u16le 512us
                    [| 0uy |]
                ]
             else [||])
        ]
    let body =
        if dataBeforeComm then Array.append dataBody commBody
        else Array.append commBody dataBody
    if withConfigHeader then
        let total = uint16 (9 + body.Length)
        Array.concat [
            [| 9uy; USB_DESC_CONFIGURATION |]
            u16le total
            [| 2uy; 1uy; 0uy; 0x80uy; 50uy |]
            body
        ]
    else
        body

let mkNotifConnection (ifNum: uint16) (value: uint16) : byte[] =
    Array.concat [
        [| USB_REQ_TYPE_CLASS_IF_IN; NOTIF_NETWORK_CONNECTION |]
        u16le value
        u16le ifNum
        u16le 0us
    ]

let mkNotifSpeed (ifNum: uint16) (downBps: uint32) (upBps: uint32) : byte[] =
    Array.concat [
        [| USB_REQ_TYPE_CLASS_IF_IN; NOTIF_CONNECTION_SPEED_CHANGE |]
        u16le 0us
        u16le ifNum
        u16le 8us
        u32le downBps
        u32le upBps
    ]

// ============================================================================
// Behavioral Fake CDC-NCM 1.0 Device Model
// ============================================================================

type FakeNcmDevice =
    { CommIfNum: uint16
      ConfigDesc: byte[]
      MacStringDesc: byte[]
      Params: NtbParameters
      Capabilities: byte
      mutable InputSize: uint32
      mutable MaxInDatagrams: uint16
      mutable Format: NtbFormat
      mutable CrcMode: CrcMode
      mutable PacketFilter: uint16
      mutable Connected: bool
      mutable DownBps: uint32
      mutable UpBps: uint32
      mutable TxSeq: uint16 }

let createFakeDevice (caps: byte) (ntbParams: NtbParameters) (macStr: string) : FakeNcmDevice =
    { CommIfNum = 0us
      ConfigDesc = mkConfigDesc true 0uy 1uy 0uy 1uy 3uy 1514us NCM_VERSION_1_0 caps true true true true true false
      MacStringDesc = mkUsbStringDesc macStr
      Params = ntbParams
      Capabilities = caps
      InputSize = ntbParams.NtbInMaxSize
      MaxInDatagrams = 0us
      Format = Ntb16
      CrcMode = CrcNone
      PacketFilter = 0us
      Connected = false
      DownBps = 0u
      UpBps = 0u
      TxSeq = 0us }

let fakeHandleControl (dev: FakeNcmDevice) (setupBytes: byte[]) (dataOut: byte[]) : Result<byte[], string> =
    match decodeSetupPacket setupBytes with
    | NcmErr e -> Error (sprintf "bad setup: %A" e)
    | NcmOk s ->
        if s.Index <> dev.CommIfNum then
            Error "wrong interface index"
        elif s.RequestType = USB_REQ_TYPE_CLASS_IF_IN && s.Request = REQ_GET_NTB_PARAMETERS && s.Value = 0us && s.Length = 28us then
            Ok (encodeNtbParameters dev.Params)
        elif s.RequestType = USB_REQ_TYPE_CLASS_IF_OUT && s.Request = REQ_SET_NTB_INPUT_SIZE && s.Value = 0us then
            if dataOut.Length <> int s.Length then Error "length mismatch"
            else
                match parseNtbInputSize dataOut with
                | NcmOk (sz, maxDg) when sz <= dev.Params.NtbInMaxSize ->
                    if dataOut.Length = 8 && (dev.Capabilities &&& NCM_CAP_NTB_INPUT_SIZE) = 0uy then
                        Error "8-byte input size not supported"
                    else
                        dev.InputSize <- sz
                        dev.MaxInDatagrams <- maxDg
                        Ok [||]
                | _ -> Error "invalid input size"
        elif s.RequestType = USB_REQ_TYPE_CLASS_IF_IN && s.Request = REQ_GET_NTB_FORMAT && s.Value = 0us && s.Length = 2us then
            Ok (encodeNtbFormat dev.Format)
        elif s.RequestType = USB_REQ_TYPE_CLASS_IF_OUT && s.Request = REQ_SET_NTB_FORMAT && s.Length = 0us then
            match s.Value with
            | 0us when (dev.Params.FormatsSupported &&& 1us) <> 0us ->
                dev.Format <- Ntb16
                Ok [||]
            | 1us when (dev.Params.FormatsSupported &&& 2us) <> 0us ->
                dev.Format <- Ntb32
                Ok [||]
            | _ -> Error "unsupported NTB format"
        elif s.RequestType = USB_REQ_TYPE_CLASS_IF_OUT && s.Request = REQ_SET_ETHERNET_PACKET_FILTER && s.Length = 0us then
            if (dev.Capabilities &&& NCM_CAP_PACKET_FILTER) = 0uy then Error "filter unsupported"
            elif (s.Value &&& (~~~ETH_FILTER_VALID_MASK)) <> 0us then Error "invalid filter bits"
            else
                dev.PacketFilter <- s.Value
                Ok [||]
        elif s.RequestType = USB_REQ_TYPE_CLASS_IF_IN && s.Request = REQ_GET_CRC_MODE && s.Value = 0us && s.Length = 2us then
            Ok (encodeCrcMode dev.CrcMode)
        elif s.RequestType = USB_REQ_TYPE_CLASS_IF_OUT && s.Request = REQ_SET_CRC_MODE && s.Length = 0us then
            if (dev.Capabilities &&& NCM_CAP_CRC_MODE) = 0uy then Error "crc mode unsupported"
            else
                match s.Value with
                | 0us ->
                    dev.CrcMode <- CrcNone
                    Ok [||]
                | 1us ->
                    dev.CrcMode <- Crc32
                    Ok [||]
                | _ -> Error "invalid crc mode"
        else
            Error "unsupported control request"

let fakeLinkEvent (dev: FakeNcmDevice) (up: bool) (downBps: uint32) (upBps: uint32) : byte[][] =
    dev.Connected <- up
    if up then
        dev.DownBps <- downBps
        dev.UpBps <- upBps
        [| mkNotifSpeed dev.CommIfNum downBps upBps; mkNotifConnection dev.CommIfNum 1us |]
    else
        dev.DownBps <- 0u
        dev.UpBps <- 0u
        [| mkNotifConnection dev.CommIfNum 0us |]

let fakeBuildInNtb (dev: FakeNcmDevice) (frames: byte[][]) : byte[] =
    let inAsOut =
        { FormatsSupported = dev.Params.FormatsSupported
          NtbInMaxSize = dev.Params.NtbInMaxSize
          NdpInDivisor = dev.Params.NdpInDivisor
          NdpInPayloadRemainder = dev.Params.NdpInPayloadRemainder
          NdpInAlignment = dev.Params.NdpInAlignment
          NtbOutMaxSize = dev.InputSize
          NdpOutDivisor = dev.Params.NdpInDivisor
          NdpOutPayloadRemainder = dev.Params.NdpInPayloadRemainder
          NdpOutAlignment = dev.Params.NdpInAlignment
          NtbOutMaxDatagrams = dev.MaxInDatagrams }
    match encodeNtb16 dev.TxSeq inAsOut 1514 (dev.CrcMode = Crc32) frames with
    | NcmOk buf ->
        dev.TxSeq <- dev.TxSeq + 1us
        buf
    | NcmErr e -> failwithf "fakeBuildInNtb failed: %A" e

// ============================================================================
// 1. CRC-32 IEEE 802.3 known vector
// ============================================================================

let crcVec = [| byte '1'; byte '2'; byte '3'; byte '4'; byte '5'; byte '6'; byte '7'; byte '8'; byte '9' |]
checkEq "CRC-32 IEEE 802.3 check vector" 0xCBF43926u (crc32 crcVec)
checkEq "CRC-32 empty" 0x00000000u (crc32 [||])

// ============================================================================
// 2. Descriptor & MAC parsing
// ============================================================================

let defaultCaps =
    NCM_CAP_PACKET_FILTER ||| NCM_CAP_CRC_MODE ||| NCM_CAP_NTB_INPUT_SIZE ||| NCM_CAP_MAX_DATAGRAM

let defaultParams =
    { FormatsSupported = 0x0003us // NTB-16 and NTB-32
      NtbInMaxSize = 16384u
      NdpInDivisor = 4us
      NdpInPayloadRemainder = 0us
      NdpInAlignment = 4us
      NtbOutMaxSize = 16384u
      NdpOutDivisor = 4us
      NdpOutPayloadRemainder = 2us
      NdpOutAlignment = 16us
      NtbOutMaxDatagrams = 4us }

let dev = createFakeDevice defaultCaps defaultParams "021A2B3C4D5E"

let parsedDescOpt = checkOk "parse full config descriptor" (parseConfigurationDescriptor dev.ConfigDesc)
let parsedDesc =
    match parsedDescOpt with
    | Some d ->
        checkEq "bcdCdc" 0x0110us d.BcdCdc
        checkEq "comm interface num" 0uy d.ControlInterface.Number
        checkEq "comm subclass" CDC_SUBCLASS_NCM d.ControlInterface.InterfaceSubClass
        checkEq "union ctrl" 0uy d.Union.ControlInterface
        checkEq "union sub" 1uy d.Union.SubordinateInterface
        checkEq "data idle alt" (Some 0uy) (d.DataIdleInterface |> Option.map (fun i -> i.AltSetting))
        checkEq "data active num" 1uy d.DataInterface.Number
        checkEq "data active alt" 1uy d.DataInterface.AltSetting
        checkEq "mac string index" 3uy d.EthernetFunc.MacStringIndex
        checkEq "max segment size" 1514us d.EthernetFunc.MaxSegmentSize
        checkEq "ncm version" NCM_VERSION_1_0 d.NcmFunc.BcdNcmVersion
        checkEq "ncm caps" defaultCaps d.NcmFunc.Capabilities
        checkEq "intr IN ep" 0x81uy d.InterruptInEp.Address
        checkEq "bulk IN ep" 0x82uy d.BulkInEp.Address
        checkEq "bulk OUT ep" 0x02uy d.BulkOutEp.Address
        d
    | None -> failwith "cannot continue without parsedDesc"

// Standalone interface stream + Data interface appearing before Comm interface
let reversedDesc = mkConfigDesc false 2uy 3uy 2uy 3uy 5uy 1518us NCM_VERSION_1_0 NCM_CAP_PACKET_FILTER true true true true true true
match checkOk "parse reversed descriptor stream" (parseConfigurationDescriptor reversedDesc) with
| Some d ->
    checkEq "reversed comm num" 2uy d.ControlInterface.Number
    checkEq "reversed data num" 3uy d.DataInterface.Number
    checkEq "reversed MSS" 1518us d.EthernetFunc.MaxSegmentSize
| None -> ()

// Invalid descriptor cases
checkErr "desc empty" ErrBufferTooShort (parseConfigurationDescriptor [||])
checkErr "desc truncated config" ErrInvalidDescriptor (parseConfigurationDescriptor (Array.sub dev.ConfigDesc 0 8))
checkErr "desc bad wTotalLength" ErrInvalidDescriptor (parseConfigurationDescriptor (let c = Array.copy dev.ConfigDesc in wrU16Le c 2 9999us; c))
checkErr "desc missing union" ErrMissingFunctionalDesc (parseConfigurationDescriptor (mkConfigDesc true 0uy 1uy 0uy 1uy 3uy 1514us NCM_VERSION_1_0 0uy false true true true true false))
checkErr "desc missing ethernet" ErrMissingFunctionalDesc (parseConfigurationDescriptor (mkConfigDesc true 0uy 1uy 0uy 1uy 3uy 1514us NCM_VERSION_1_0 0uy true false true true true false))
checkErr "desc missing ncm" ErrMissingFunctionalDesc (parseConfigurationDescriptor (mkConfigDesc true 0uy 1uy 0uy 1uy 3uy 1514us NCM_VERSION_1_0 0uy true true false true true false))
checkErr "desc missing intr ep" ErrMissingEndpoint (parseConfigurationDescriptor (mkConfigDesc true 0uy 1uy 0uy 1uy 3uy 1514us NCM_VERSION_1_0 0uy true true true false true false))
checkErr "desc missing data alt1" ErrMissingEndpoint (parseConfigurationDescriptor (mkConfigDesc true 0uy 1uy 0uy 1uy 3uy 1514us NCM_VERSION_1_0 0uy true true true true false false))
checkErr "desc wrong ncm version" ErrUnsupportedVersion (parseConfigurationDescriptor (mkConfigDesc true 0uy 1uy 0uy 1uy 3uy 1514us 0x0200us 0uy true true true true true false))
checkErr "desc mismatched union ctrl" ErrInvalidDescriptor (parseConfigurationDescriptor (mkConfigDesc true 0uy 1uy 7uy 1uy 3uy 1514us NCM_VERSION_1_0 0uy true true true true true false))
checkErr "desc tiny MSS" ErrInvalidDescriptor (parseConfigurationDescriptor (mkConfigDesc true 0uy 1uy 0uy 1uy 3uy 40us NCM_VERSION_1_0 0uy true true true true true false))
checkErr "desc truncated tail" ErrInvalidDescriptor (parseConfigurationDescriptor (Array.sub dev.ConfigDesc 0 (dev.ConfigDesc.Length - 2)))

// MAC parsing & formatting
let parsedMac =
    match checkOk "parse USB UTF-16LE MAC string" (parseUsbStringDescriptorMac dev.MacStringDesc) with
    | Some m ->
        checkEq "MAC bytes" [| 0x02uy; 0x1Auy; 0x2Buy; 0x3Cuy; 0x4Duy; 0x5Euy |] m
        checkEq "formatMac" "02:1A:2B:3C:4D:5E" (formatMac m)
        check "isValidUnicastMac" (isValidUnicastMac m)
        m
    | None -> failwith "bad mac"

checkEq "parseMacHex colons" (NcmOk parsedMac) (parseMacHex "02:1a:2b:3c:4d:5e")
checkEq "parseMacHex hyphens" (NcmOk parsedMac) (parseMacHex "02-1A-2B-3C-4D-5E")
checkErr "parseMacHex mixed sep" ErrInvalidMac (parseMacHex "02:1A-2B:3C:4D:5E")
checkErr "parseMacHex bad char" ErrInvalidMac (parseMacHex "021A2B3C4D5G")
checkErr "parseMacHex bad len" ErrInvalidMac (parseMacHex "021A2B")
check "multicast mac rejected" (not (isValidUnicastMac [| 0x01uy; 0uy; 0x5Euy; 0uy; 0uy; 1uy |]))
check "zero mac rejected" (not (isValidUnicastMac [| 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]))
let badUtf16Mac = Array.copy dev.MacStringDesc
badUtf16Mac.[3] <- 0x01uy // non-ASCII high byte
checkErr "USB string MAC non-ASCII" ErrInvalidMac (parseUsbStringDescriptorMac badUtf16Mac)
let shortMacDesc = mkUsbStringDesc "021A2B"
checkErr "USB string MAC too short" ErrInvalidMac (parseUsbStringDescriptorMac shortMacDesc)

// ============================================================================
// 3. Control requests roundtrips against FakeNcmDevice
// ============================================================================

let getParamsPkt = makeGetNtbParameters 0us
let getParamsWire = encodeSetupPacket getParamsPkt
checkEq "setup decode roundtrip" (NcmOk getParamsPkt) (decodeSetupPacket getParamsWire)
checkErr "setup bad length" ErrInvalidSetup (decodeSetupPacket [| 1uy; 2uy |])

let negotiatedParams =
    match fakeHandleControl dev getParamsWire [||] with
    | Ok resp ->
        match checkOk "parse GET_NTB_PARAMETERS" (parseNtbParameters resp) with
        | Some p ->
            checkEq "params roundtrip" defaultParams p
            p
        | None -> failwith "bad params"
    | Error msg -> failwith msg

// Invalid NTB parameters responses
checkErr "params short" ErrBufferTooShort (parseNtbParameters (Array.zeroCreate 20))
checkErr "params wrong length" ErrInvalidResponse (parseNtbParameters (Array.zeroCreate 30))
let badParamsWLen = encodeNtbParameters defaultParams
wrU16Le badParamsWLen 0 24us
checkErr "params bad wLength" ErrInvalidResponse (parseNtbParameters badParamsWLen)
checkErr "params no NTB-16 bit" ErrInvalidParameter (parseNtbParameters (encodeNtbParameters { defaultParams with FormatsSupported = 2us }))
checkErr "params NtbInMaxSize < 2048" ErrInvalidParameter (parseNtbParameters (encodeNtbParameters { defaultParams with NtbInMaxSize = 1024u }))
checkErr "params non-pow2 divisor" ErrInvalidParameter (parseNtbParameters (encodeNtbParameters { defaultParams with NdpOutDivisor = 6us }))
checkErr "params remainder >= divisor" ErrInvalidParameter (parseNtbParameters (encodeNtbParameters { defaultParams with NdpOutDivisor = 8us; NdpOutPayloadRemainder = 8us }))
checkErr "params non-pow2 align" ErrInvalidParameter (parseNtbParameters (encodeNtbParameters { defaultParams with NdpInAlignment = 12us }))

// SET_NTB_INPUT_SIZE (4-byte and 8-byte)
match checkOk "make SET_NTB_INPUT_SIZE 4B" (makeSetNtbInputSize 0us 8192u None) with
| Some (setup, payload) ->
    checkEq "SET_NTB_INPUT_SIZE 4B ok" (Ok [||]) (fakeHandleControl dev (encodeSetupPacket setup) payload)
    checkEq "dev.InputSize updated" 8192u dev.InputSize
    checkEq "dev.MaxInDatagrams reset" 0us dev.MaxInDatagrams
| None -> ()

match checkOk "make SET_NTB_INPUT_SIZE 8B" (makeSetNtbInputSize 0us 12288u (Some 6us)) with
| Some (setup, payload) ->
    checkEq "SET_NTB_INPUT_SIZE 8B ok" (Ok [||]) (fakeHandleControl dev (encodeSetupPacket setup) payload)
    checkEq "dev.InputSize updated 8B" 12288u dev.InputSize
    checkEq "dev.MaxInDatagrams updated" 6us dev.MaxInDatagrams
| None -> ()

checkErr "SET_NTB_INPUT_SIZE < 2048" ErrInvalidParameter (makeSetNtbInputSize 0us 1500u None)
let badInSzReserved = Array.concat [ u32le 4096u; u16le 2us; u16le 1us ]
checkErr "parseNtbInputSize non-zero reserved" ErrInvalidResponse (parseNtbInputSize badInSzReserved)

// Create driver state
let state =
    match checkOk "createState" (createState parsedDesc parsedMac negotiatedParams) with
    | Some s -> s
    | None -> failwith "createState failed"

// GET/SET_NTB_FORMAT
match fakeHandleControl dev (encodeSetupPacket (makeGetNtbFormat 0us)) [||] with
| Ok r -> checkEq "initial GET_NTB_FORMAT" (NcmOk Ntb16) (parseNtbFormat r)
| Error m -> failwith m
checkErr "parseNtbFormat invalid" ErrInvalidResponse (parseNtbFormat (u16le 2us))
match checkOk "setNtbFormat Ntb32" (setNtbFormat state Ntb32) with
| Some setup ->
    checkEq "SET_NTB_FORMAT Ntb32 ok" (Ok [||]) (fakeHandleControl dev (encodeSetupPacket setup) [||])
    match fakeHandleControl dev (encodeSetupPacket (makeGetNtbFormat 0us)) [||] with
    | Ok r -> checkEq "GET_NTB_FORMAT Ntb32" (NcmOk Ntb32) (parseNtbFormat r)
    | Error m -> failwith m
| None -> ()
match checkOk "setNtbFormat back to Ntb16" (setNtbFormat state Ntb16) with
| Some setup -> checkEq "SET_NTB_FORMAT Ntb16 ok" (Ok [||]) (fakeHandleControl dev (encodeSetupPacket setup) [||])
| None -> ()

// SET_ETHERNET_PACKET_FILTER
let filterMask = ETH_FILTER_DIRECTED ||| ETH_FILTER_BROADCAST ||| ETH_FILTER_MULTICAST
match checkOk "setPacketFilter valid" (setPacketFilter state filterMask) with
| Some setup ->
    checkEq "SET_ETHERNET_PACKET_FILTER ok" (Ok [||]) (fakeHandleControl dev (encodeSetupPacket setup) [||])
    checkEq "dev.PacketFilter updated" filterMask dev.PacketFilter
    checkEq "state.PacketFilter updated" filterMask state.PacketFilter
| None -> ()
checkErr "setPacketFilter invalid bit" ErrInvalidParameter (setPacketFilter state 0x0020us)

// GET/SET_CRC_MODE
match fakeHandleControl dev (encodeSetupPacket (makeGetCrcMode 0us)) [||] with
| Ok r -> checkEq "initial GET_CRC_MODE" (NcmOk CrcNone) (parseCrcMode r)
| Error m -> failwith m
checkErr "parseCrcMode invalid" ErrInvalidResponse (parseCrcMode (u16le 9us))
match checkOk "setCrcMode Crc32" (setCrcMode state Crc32) with
| Some setup ->
    checkEq "SET_CRC_MODE Crc32 ok" (Ok [||]) (fakeHandleControl dev (encodeSetupPacket setup) [||])
    match fakeHandleControl dev (encodeSetupPacket (makeGetCrcMode 0us)) [||] with
    | Ok r -> checkEq "GET_CRC_MODE Crc32" (NcmOk Crc32) (parseCrcMode r)
    | Error m -> failwith m
| None -> ()
match checkOk "setCrcMode CrcNone" (setCrcMode state CrcNone) with
| Some setup -> checkEq "SET_CRC_MODE CrcNone ok" (Ok [||]) (fakeHandleControl dev (encodeSetupPacket setup) [||])
| None -> ()

// Capability gating on minimal device (no filter, no CRC, NTB-16 only)
let minDesc =
    match parseConfigurationDescriptor (mkConfigDesc true 0uy 1uy 0uy 1uy 3uy 1514us NCM_VERSION_1_0 0uy true true true true true false) with
    | NcmOk d -> d
    | NcmErr e -> failwithf "%A" e
let minParams = { defaultParams with FormatsSupported = 1us }
let minState =
    match createState minDesc parsedMac minParams with
    | NcmOk s -> s
    | NcmErr e -> failwithf "%A" e
checkErr "cap gate packet filter" ErrUnsupportedCapability (setPacketFilter minState ETH_FILTER_PROMISCUOUS)
checkErr "cap gate crc32" ErrUnsupportedCapability (setCrcMode minState Crc32)
checkErr "cap gate ntb32" ErrUnsupportedCapability (setNtbFormat minState Ntb32)

// ============================================================================
// 4. Interrupt notifications & link state machine
// ============================================================================

// TX/RX fail closed while link is down
let sampleF1 = mkEthFrame 0xAAuy 0x02uy 0x0800us 46 1
checkErr "tx while link down" ErrLinkDown (transmitFrames state [| sampleF1 |])
checkEq "tx drop counted while down" 1L state.Stats.TxDrops
let downRxNtb = fakeBuildInNtb dev [| sampleF1 |]
checkErr "rx while link down" ErrLinkDown (receiveNtb16 state downRxNtb)
checkEq "rx drop counted while down" 1L state.Stats.RxDrops

// Bring link up at 1 Gbps down / 500 Mbps up
let upNotifs = fakeLinkEvent dev true 1000000000u 500000000u
for n in upNotifs do
    checkOk "apply link-up notification" (applyNotificationBytes state n) |> ignore
check "link is up" state.LinkUp
checkEq "downBps" 1000000000u state.DownBps
checkEq "upBps" 500000000u state.UpBps
checkEq "flaps still 0" 0L state.LinkFlaps

// Link flap down -> up -> down
let downNotifs1 = fakeLinkEvent dev false 0u 0u
for n in downNotifs1 do
    checkOk "apply link-down 1" (applyNotificationBytes state n) |> ignore
check "link is down 1" (not state.LinkUp)
checkEq "downBps zeroed" 0u state.DownBps
checkEq "upBps zeroed" 0u state.UpBps
checkEq "flaps incremented to 1" 1L state.LinkFlaps

// Duplicate disconnect must NOT double-count flap
checkOk "apply duplicate link-down" (applyNotificationBytes state (mkNotifConnection 0us 0us)) |> ignore
checkEq "flaps still 1" 1L state.LinkFlaps

let upNotifs2 = fakeLinkEvent dev true 2500000000u 2500000000u
for n in upNotifs2 do
    checkOk "apply link-up 2" (applyNotificationBytes state n) |> ignore
check "link is up 2" state.LinkUp
checkEq "downBps 2.5G" 2500000000u state.DownBps

// Malformed notifications
checkErr "notif too short" ErrBufferTooShort (decodeNotification 0us [| 0xA1uy; 0uy |])
let badBm = mkNotifConnection 0us 1us
badBm.[0] <- 0x21uy
checkErr "notif bad bmRequestType" ErrInvalidNotification (decodeNotification 0us badBm)
checkErr "notif wrong interface" ErrInvalidNotification (decodeNotification 1us (mkNotifConnection 0us 1us))
checkErr "notif bad connection value" ErrInvalidNotification (decodeNotification 0us (mkNotifConnection 0us 2us))
checkErr "notif truncated speed" ErrInvalidNotification (decodeNotification 0us (Array.sub (mkNotifSpeed 0us 100u 100u) 0 12))
checkErr "notif unknown code" ErrInvalidNotification (decodeNotification 0us [| USB_REQ_TYPE_CLASS_IF_IN; 0x55uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |])

// ============================================================================
// 5. NTB16 single & multi-datagram aggregation with alignment/divisor/remainder
// ============================================================================

let combos =
    [ (4us, 0us, 4us)
      (4us, 2us, 4us)
      (8us, 6us, 16us)
      (16us, 4us, 32us)
      (64us, 14us, 64us) ]

for (div, rem, align) in combos do
    let p =
        { defaultParams with
            NdpOutDivisor = div
            NdpOutPayloadRemainder = rem
            NdpOutAlignment = align
            NtbOutMaxDatagrams = 8us }
    let fA = mkEthFrame 0x11uy 0x02uy 0x0800us 46 10
    let fB = mkEthFrame 0x22uy 0x02uy 0x0806us 28 20
    let fC = mkEthFrame 0x33uy 0x02uy 0x86DDus 123 30
    let frames = [| fA; fB; fC |]
    let label = sprintf "NTB16 combo div=%d rem=%d align=%d" div rem align
    match checkOk label (encodeNtb16 42us p 1514 false frames) with
    | Some ntb ->
        let ndpIdx = int (rdU16Le ntb 10)
        checkEq (label + " ndp alignment") 0 (ndpIdx % int align)
        for k = 0 to frames.Length - 1 do
            let dgIdx = int (rdU16Le ntb (ndpIdx + 8 + k * 4))
            let dgLen = int (rdU16Le ntb (ndpIdx + 8 + k * 4 + 2))
            checkEq (sprintf "%s dg[%d] rem" label k) (int rem) (dgIdx % int div)
            checkEq (sprintf "%s dg[%d] len" label k) frames.[k].Length dgLen
        match checkOk (label + " decode") (decodeNtb16 (int align) 1514 false ntb) with
        | Some dec ->
            checkEq (label + " seq") 42us dec.Sequence
            checkEq (label + " usedCrc") false dec.UsedCrc
            checkEq (label + " frame count") 3 dec.Frames.Length
            checkEq (label + " frame 0") fA dec.Frames.[0]
            checkEq (label + " frame 1") fB dec.Frames.[1]
            checkEq (label + " frame 2") fC dec.Frames.[2]
        | None -> ()
    | None -> ()

// Single datagram TX roundtrip through NcmState
let singleFrame = mkEthFrame 0xFFuy 0x02uy 0x0806us 46 77
let txBeforeBytes = state.Stats.TxBytes
match checkOk "state single TX" (transmitFrames state [| singleFrame |]) with
| Some ntb ->
    checkEq "TX seq incremented" 1us state.TxSequence
    checkEq "TX ntbs" 1L state.Stats.TxNtbs
    checkEq "TX frames" 1L state.Stats.TxFrames
    checkEq "TX bytes exact payload" (txBeforeBytes + int64 singleFrame.Length) state.Stats.TxBytes
    match checkOk "decode single TX" (decodeNtb16 16 1514 false ntb) with
    | Some dec ->
        checkEq "single TX seq 0" 0us dec.Sequence
        checkEq "single TX frames" [| singleFrame |] dec.Frames
    | None -> ()
| None -> ()

// Chained NDP16 decoding test (2 valid NDPs inside one NTB16)
let buildChainedNtb16 (seq: uint16) (f1: byte[]) (f2: byte[]) (ndp2Overlap: bool) (dgCrossOverlap: bool) : byte[] =
    let ndp1Off = 12
    let ndp2Off = if ndp2Overlap then 24 else 28 // NDP1 spans [12..28)
    let dg1Off = if dgCrossOverlap then ndp2Off + 4 else 48
    let dg2Off = dg1Off + f1.Length + 4
    let total = max (ndp2Off + 16) (dg2Off + f2.Length)
    let b = Array.zeroCreate<byte> total
    wrU32Le b 0 NTH16_SIG
    wrU16Le b 4 12us
    wrU16Le b 6 seq
    wrU16Le b 8 (uint16 total)
    wrU16Le b 10 (uint16 ndp1Off)
    // NDP1
    wrU32Le b ndp1Off NDP16_SIG_NOCRC
    wrU16Le b (ndp1Off + 4) 16us
    wrU16Le b (ndp1Off + 6) (uint16 ndp2Off)
    wrU16Le b (ndp1Off + 8) (uint16 dg1Off)
    wrU16Le b (ndp1Off + 10) (uint16 f1.Length)
    // NDP2
    wrU32Le b ndp2Off NDP16_SIG_NOCRC
    wrU16Le b (ndp2Off + 4) 16us
    wrU16Le b (ndp2Off + 6) 0us
    wrU16Le b (ndp2Off + 8) (uint16 dg2Off)
    wrU16Le b (ndp2Off + 10) (uint16 f2.Length)
    Array.blit f1 0 b dg1Off f1.Length
    Array.blit f2 0 b dg2Off f2.Length
    b

let cf1 = mkEthFrame 0x41uy 0x02uy 0x0800us 20 3
let cf2 = mkEthFrame 0x42uy 0x02uy 0x0800us 24 4
let validChained = buildChainedNtb16 9us cf1 cf2 false false
match checkOk "decode chained NDP16" (decodeNtb16 4 1514 false validChained) with
| Some dec ->
    checkEq "chained seq" 9us dec.Sequence
    checkEq "chained frames" [| cf1; cf2 |] dec.Frames
| None -> ()

// Cross-NDP overlap attacks
checkErr "overlapping chained NDPs" ErrNdpOverlap (decodeNtb16 4 1514 false (buildChainedNtb16 1us cf1 cf2 true false))
let dgCrossOverlapNtb = Array.copy validChained
wrU16Le dgCrossOverlapNtb (12 + 8) 32us // NDP1 datagram pointer aims into valid NDP2 [28..44) without corrupting NDP2 header
checkErr "datagram overlapping later NDP" ErrDatagramOverlap (decodeNtb16 4 1514 false dgCrossOverlapNtb)

// ============================================================================
// 6. Optional NCM1 CRC-32 (valid & corrupted rejection)
// ============================================================================

match checkOk "enable CRC-32 mode" (setCrcMode state Crc32) with
| Some setup -> checkEq "fake dev CRC-32 on" (Ok [||]) (fakeHandleControl dev (encodeSetupPacket setup) [||])
| None -> ()

let crcF1 = mkEthFrame 0xA1uy 0x02uy 0x0800us 60 11
let crcF2 = mkEthFrame 0xA2uy 0x02uy 0x0800us 100 22
let crcTxNtb =
    match checkOk "TX NCM1 CRC-32" (transmitFrames state [| crcF1; crcF2 |]) with
    | Some ntb ->
        let ndpIdx = int (rdU16Le ntb 10)
        checkEq "NDP16 sig is NCM1" NDP16_SIG_CRC32 (rdU32Le ntb ndpIdx)
        let dg0Idx = int (rdU16Le ntb (ndpIdx + 8))
        let dg0Len = int (rdU16Le ntb (ndpIdx + 10))
        checkEq "NCM1 dg0Len includes 4B CRC" (crcF1.Length + 4) dg0Len
        checkEq "NCM1 dg0 CRC matches" (crc32 crcF1) (rdU32Le ntb (dg0Idx + crcF1.Length))
        match checkOk "decode valid NCM1" (decodeNtb16 16 1514 true ntb) with
        | Some dec ->
            check "NCM1 usedCrc true" dec.UsedCrc
            checkEq "NCM1 frame 0" crcF1 dec.Frames.[0]
            checkEq "NCM1 frame 1" crcF2 dec.Frames.[1]
        | None -> ()
        ntb
    | None -> failwith "crc tx failed"

// Corrupt a payload byte in NCM1
let corruptPayload = Array.copy crcTxNtb
let pNdpIdx = int (rdU16Le corruptPayload 10)
let pDg0Idx = int (rdU16Le corruptPayload (pNdpIdx + 8))
corruptPayload.[pDg0Idx + 15] <- corruptPayload.[pDg0Idx + 15] ^^^ 0xFFuy
checkErr "NCM1 corrupted payload" ErrBadCrc (receiveNtb16 state corruptPayload)
checkEq "crc error stat 1" 1L state.Stats.CrcErrors
checkEq "malformed stat 1" 1L state.Stats.MalformedNtbs

// Corrupt a CRC trailer byte in NCM1
let corruptCrc = Array.copy crcTxNtb
corruptCrc.[pDg0Idx + crcF1.Length] <- corruptCrc.[pDg0Idx + crcF1.Length] ^^^ 0x01uy
checkErr "NCM1 corrupted trailer" ErrBadCrc (receiveNtb16 state corruptCrc)
checkEq "crc error stat 2" 2L state.Stats.CrcErrors
checkEq "malformed stat 2" 2L state.Stats.MalformedNtbs

// Reject NCM0 when CRC mode is enabled (prevent downgrade)
let ncm0WhenCrcRequired =
    match encodeNtb16 0us defaultParams 1514 false [| crcF1 |] with
    | NcmOk b -> b
    | NcmErr e -> failwithf "%A" e
checkErr "NCM0 rejected when Crc32 active" ErrMissingCrc (receiveNtb16 state ncm0WhenCrcRequired)

// Valid NCM1 RX from fake device
let rxCrcNtb = fakeBuildInNtb dev [| crcF1; crcF2 |]
match checkOk "RX valid NCM1 from fake dev" (receiveNtb16 state rxCrcNtb) with
| Some frames ->
    checkEq "RX NCM1 frames" [| crcF1; crcF2 |] frames
| None -> ()

// Turn CRC-32 back off for remaining tests
match checkOk "disable CRC-32 mode" (setCrcMode state CrcNone) with
| Some setup -> checkEq "fake dev CRC-32 off" (Ok [||]) (fakeHandleControl dev (encodeSetupPacket setup) [||])
| None -> ()

// ============================================================================
// 7. Max-datagram / MTU / NTB-size overflow rejection
// ============================================================================

let fSmall = mkEthFrame 0x55uy 0x02uy 0x0800us 46 1
checkErr "encode 0 frames" ErrNoDatagrams (encodeNtb16 0us defaultParams 1514 false [||])
checkErr "exceed NtbOutMaxDatagrams (4)" ErrTooManyDatagrams (encodeNtb16 0us defaultParams 1514 false [| fSmall; fSmall; fSmall; fSmall; fSmall |])
checkErr "frame below ETH_HDR_LEN (13B)" ErrDatagramLength (encodeNtb16 0us defaultParams 1514 false [| Array.zeroCreate 13 |])
checkErr "frame exceeds MTU (1515B)" ErrDatagramLength (encodeNtb16 0us defaultParams 1514 false [| Array.zeroCreate 1515 |])

// Exceed dwNtbOutMaxSize (2048 bytes with 2x1500B frames)
let tightParams = { defaultParams with NtbOutMaxSize = 2048u; NtbOutMaxDatagrams = 0us }
let fBig = mkEthFrame 0x66uy 0x02uy 0x0800us 1486 9 // 1500B total
checkErr "NTB exceeds dwNtbOutMaxSize" ErrNtbTooLarge (encodeNtb16 0us tightParams 1514 false [| fBig; fBig |])

// ============================================================================
// 8. Truncated / corrupted NTH16 / NDP16 / overlapping-datagram rejection
// ============================================================================

let validBase =
    match encodeNtb16 7us { defaultParams with NdpOutAlignment = 4us; NdpOutPayloadRemainder = 0us } 1514 false [| fSmall; fSmall |] with
    | NcmOk b -> b
    | NcmErr e -> failwithf "%A" e

checkErr "truncated NTH16" ErrBufferTooShort (decodeNtb16 4 1514 false (Array.sub validBase 0 11))

let badNthSig = Array.copy validBase
badNthSig.[0] <- 0xFFuy
checkErr "bad NTH16 signature" ErrBadNthSignature (decodeNtb16 4 1514 false badNthSig)

let badHdrLen = Array.copy validBase
wrU16Le badHdrLen 4 16us
checkErr "bad NTH16 wHeaderLength" ErrBadNthHeaderLength (decodeNtb16 4 1514 false badHdrLen)

let blockTooSmall = Array.copy validBase
wrU16Le blockTooSmall 8 8us
checkErr "NTH16 wBlockLength < 12" ErrBadBlockLength (decodeNtb16 4 1514 false blockTooSmall)

let blockTooLarge = Array.copy validBase
wrU16Le blockTooLarge 8 (uint16 (validBase.Length + 1))
checkErr "NTH16 wBlockLength > bufLen" ErrBadBlockLength (decodeNtb16 4 1514 false blockTooLarge)

// Trailing bytes beyond wBlockLength must be ignored safely
let paddedTail = Array.append validBase [| 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy |]
checkOk "trailing bytes after wBlockLength accepted" (decodeNtb16 4 1514 false paddedTail) |> ignore

let badNdpAlign = Array.copy validBase
wrU16Le badNdpAlign 10 14us
checkErr "unaligned wNdpIndex" ErrBadNdpAlignment (decodeNtb16 4 1514 false badNdpAlign)
checkErr "NDP misaligned to 16" ErrBadNdpAlignment (decodeNtb16 16 1514 false validBase)

let badNdpSig = Array.copy validBase
wrU32Le badNdpSig 12 0x394D434Eu // "NCM9"
checkErr "bad NDP16 signature" ErrBadNdpSignature (decodeNtb16 4 1514 false badNdpSig)

let ndpTooShort = Array.copy validBase
wrU16Le ndpTooShort 16 12us
checkErr "NDP16 wLength < 16" ErrBadNdpLength (decodeNtb16 4 1514 false ndpTooShort)

let ndpUnalignedLen = Array.copy validBase
wrU16Le ndpUnalignedLen 16 18us
checkErr "NDP16 wLength not multiple of 4" ErrBadNdpLength (decodeNtb16 4 1514 false ndpUnalignedLen)

let ndpOob = Array.copy validBase
wrU16Le ndpOob 16 (uint16 validBase.Length)
checkErr "NDP16 wLength out of bounds" ErrBadNdpLength (decodeNtb16 4 1514 false ndpOob)

let ndpCycle = Array.copy validBase
wrU16Le ndpCycle 18 12us
checkErr "NDP16 cyclic wNextNdpIndex" ErrNdpOverlap (decodeNtb16 4 1514 false ndpCycle)

let halfZeroIdx = Array.copy validBase
wrU16Le halfZeroIdx 20 0us
checkErr "half-zero datagram index" ErrBadDatagramEntry (decodeNtb16 4 1514 false halfZeroIdx)

let halfZeroLen = Array.copy validBase
wrU16Le halfZeroLen 22 0us
checkErr "half-zero datagram length" ErrBadDatagramEntry (decodeNtb16 4 1514 false halfZeroLen)

let missingTerm = Array.append validBase (Array.zeroCreate<byte> 60)
wrU16Le missingTerm 8 (uint16 missingTerm.Length)
wrU16Le missingTerm 28 (uint16 validBase.Length)
wrU16Le missingTerm 30 60us
checkErr "missing NDP16 terminator" ErrBadDatagramEntry (decodeNtb16 4 1514 false missingTerm)

// Non-zero entry after terminator
let afterTerm = Array.zeroCreate<byte> 128
wrU32Le afterTerm 0 NTH16_SIG
wrU16Le afterTerm 4 12us
wrU16Le afterTerm 6 1us
wrU16Le afterTerm 8 128us
wrU16Le afterTerm 10 12us
wrU32Le afterTerm 12 NDP16_SIG_NOCRC
wrU16Le afterTerm 16 20us // 3 entries
wrU16Le afterTerm 18 0us
wrU16Le afterTerm 20 40us; wrU16Le afterTerm 22 60us // valid
wrU16Le afterTerm 24 0us;  wrU16Le afterTerm 26 0us  // terminator
wrU16Le afterTerm 28 40us; wrU16Le afterTerm 30 16us // garbage after terminator
checkErr "non-zero entry after terminator" ErrBadDatagramEntry (decodeNtb16 4 1514 false afterTerm)

let dgOob = Array.copy validBase
wrU16Le dgOob 22 (uint16 validBase.Length)
checkErr "datagram out of bounds" ErrDatagramOutOfBounds (decodeNtb16 4 1514 false dgOob)

let dgOverlapNdp = Array.copy validBase
wrU16Le dgOverlapNdp 20 16us
wrU16Le dgOverlapNdp 22 60us
checkErr "datagram overlapping NDP16" ErrDatagramOverlap (decodeNtb16 4 1514 false dgOverlapNdp)

let dgOverlapDg = Array.copy validBase
let dg0Start = rdU16Le dgOverlapDg 20
wrU16Le dgOverlapDg 24 (dg0Start + 10us) // overlaps first datagram
checkErr "overlapping datagrams" ErrDatagramOverlap (decodeNtb16 4 1514 false dgOverlapDg)

let dgTooShort = Array.copy validBase
wrU16Le dgTooShort 22 10us
checkErr "datagram shorter than ETH_HDR_LEN" ErrDatagramLength (decodeNtb16 4 1514 false dgTooShort)

let dgTooLong = Array.copy validBase
checkErr "datagram exceeds maxSegmentSize" ErrDatagramLength (decodeNtb16 4 50 false dgTooLong)

// ============================================================================
// 9. Sequence counter tracking, wraparound & gap accounting
// ============================================================================

let seqState =
    match createState parsedDesc parsedMac negotiatedParams with
    | NcmOk s -> s
    | NcmErr e -> failwithf "%A" e
applyNotification seqState (NetworkConnection true)

let seqDev = createFakeDevice defaultCaps negotiatedParams "021A2B3C4D5E"
let sendSeq (seq: uint16) =
    seqDev.TxSeq <- seq
    let ntb = fakeBuildInNtb seqDev [| fSmall |]
    receiveNtb16 seqState ntb

checkOk "seq first=65534" (sendSeq 65534us) |> ignore
checkEq "seq gaps after first" 0L seqState.Stats.RxSeqGaps
checkOk "seq next=65535" (sendSeq 65535us) |> ignore
checkEq "seq gaps 65534->65535" 0L seqState.Stats.RxSeqGaps
checkOk "seq wrap=0" (sendSeq 0us) |> ignore
checkEq "seq gaps 65535->0" 0L seqState.Stats.RxSeqGaps
checkOk "seq gap 0->3 (2 skipped)" (sendSeq 3us) |> ignore
checkEq "seq gaps = 2" 2L seqState.Stats.RxSeqGaps
checkOk "seq dup 3->3" (sendSeq 3us) |> ignore
checkEq "seq outOfOrder = 1" 1L seqState.Stats.RxSeqOutOfOrder
checkOk "seq jump=65535" (sendSeq 65535us) |> ignore
// Reset baseline cleanly for wraparound gap test
let seqWrapState =
    match createState parsedDesc parsedMac negotiatedParams with
    | NcmOk s -> s
    | NcmErr e -> failwithf "%A" e
applyNotification seqWrapState (NetworkConnection true)
seqDev.TxSeq <- 65535us
checkOk "wrap baseline 65535" (receiveNtb16 seqWrapState (fakeBuildInNtb seqDev [| fSmall |])) |> ignore
seqDev.TxSeq <- 2us
checkOk "wrap gap 65535->2" (receiveNtb16 seqWrapState (fakeBuildInNtb seqDev [| fSmall |])) |> ignore
checkEq "wrap gap count = 2" 2L seqWrapState.Stats.RxSeqGaps

// Malformed NTB must NOT advance or poison RxSequence
let seqBeforeBad = seqWrapState.RxSequence
let badSeqNtb = Array.copy (fakeBuildInNtb seqDev [| fSmall |])
badSeqNtb.[0] <- 0x00uy
checkErr "malformed seq NTB rejected" ErrBadNthSignature (receiveNtb16 seqWrapState badSeqNtb)
checkEq "RxSequence unchanged on malformed NTB" seqBeforeBad seqWrapState.RxSequence

// TX sequence wraparound across 65535 -> 0
seqWrapState.TxSequence <- 65535us
match checkOk "TX wrap 65535" (transmitFrames seqWrapState [| fSmall |]) with
| Some ntb ->
    checkEq "TX wire seq 65535" 65535us (rdU16Le ntb 6)
    checkEq "TX state seq wrapped to 0" 0us seqWrapState.TxSequence
| None -> ()
match checkOk "TX wrap 0" (transmitFrames seqWrapState [| fSmall |]) with
| Some ntb ->
    checkEq "TX wire seq 0" 0us (rdU16Le ntb 6)
    checkEq "TX state seq advanced to 1" 1us seqWrapState.TxSequence
| None -> ()

// ============================================================================
// Summary
// ============================================================================

printfn "=== USB CDC-NCM 1.0 tests: %d passed, %d failed ===" passed failed
if failed > 0 then exit 1
