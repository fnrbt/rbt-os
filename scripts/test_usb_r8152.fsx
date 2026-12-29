#load "../drivers/network/usb_r8152.fs"

open UsbR8152

// ============================================================================
// Pure behavioral test harness (zero File.ReadAllText / source-string checks)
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

let checkOk (name: string) (res: R8152Result<'T>) : 'T option =
    match res with
    | R8152Ok v ->
        passed <- passed + 1
        Some v
    | R8152Err e ->
        failed <- failed + 1
        printfn "FAIL: %s (unexpected error %A)" name e
        None

let checkErr (name: string) (expected: R8152Error) (res: R8152Result<'T>) =
    match res with
    | R8152Err actual when actual = expected ->
        passed <- passed + 1
    | R8152Err actual ->
        failed <- failed + 1
        printfn "FAIL: %s (expected error %A, got %A)" name expected actual
    | R8152Ok v ->
        failed <- failed + 1
        printfn "FAIL: %s (expected error %A, got Ok %A)" name expected v

// Local wire helpers independent of driver internals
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

let bswap16 (v: uint16) =
    ((v &&& 0x00FFus) <<< 8) ||| ((v &&& 0xFF00us) >>> 8)

let mkEthFrame (dst: byte) (src: byte) (ethType: uint16) (payloadLen: int) (seed: int) : byte[] =
    let f = Array.zeroCreate<byte> (14 + payloadLen)
    for i = 0 to 5 do
        f.[i] <- dst
        f.[6 + i] <- src
    f.[12] <- byte ((ethType >>> 8) &&& 0xFFus)
    f.[13] <- byte (ethType &&& 0xFFus)
    for i = 0 to payloadLen - 1 do
        f.[14 + i] <- byte ((i * 31 + seed) &&& 0xFF)
    f

// ============================================================================
// Behavioral fake Realtek RTL8152 / RTL8153 / RTL8156 device model
// ============================================================================

type FakeR8152Device =
    { PlaMem: byte[]
      UsbMem: byte[]
      mutable ResetCount: int
      mutable LastConfigUnlocked: bool
      mutable ControlRequests: int }

let createFakeDevice (tcr0: uint32) (mac: byte[]) : FakeR8152Device =
    let pla = Array.zeroCreate<byte> 65536
    let usb = Array.zeroCreate<byte> 65536
    wrU32Le pla (int PLA_TCR0) tcr0
    for i = 0 to 5 do
        pla.[int PLA_IDR + i] <- mac.[i]
    wrU16Le pla (int PLA_RMS) 1518us
    wrU32Le pla (int PLA_RCR) 0x0Au
    { PlaMem = pla
      UsbMem = usb
      ResetCount = 0
      LastConfigUnlocked = false
      ControlRequests = 0 }

let private selectMem (dev: FakeR8152Device) (wIndex: uint16) : byte[] option =
    let mcu = wIndex &&& 0xFF00us
    if mcu = MCU_TYPE_PLA then Some dev.PlaMem
    elif mcu = MCU_TYPE_USB then Some dev.UsbMem
    else None

let private isByteEnabled (byteEn: byte) (transferLen: int) (offset: int) : bool =
    let startEn = int (byteEn &&& 0x0Fuy)
    let endEn = int ((byteEn >>> 4) &&& 0x0Fuy)
    if transferLen = 4 then
        ((startEn >>> offset) &&& 1) = 1
    elif offset < 4 then
        ((startEn >>> offset) &&& 1) = 1
    elif offset >= transferLen - 4 then
        let lane = offset - (transferLen - 4)
        ((endEn >>> lane) &&& 1) = 1
    else
        true

let fakeControlIn (dev: FakeR8152Device) (setup: UsbSetupPacket) : byte[] option =
    dev.ControlRequests <- dev.ControlRequests + 1
    if setup.RequestType <> USB_REQ_TYPE_VENDOR_DEV_IN
       || setup.Request <> RTL8152_REQ_GET_REGS
       || (int setup.Value &&& 3) <> 0
       || setup.Length = 0us
       || (int setup.Length % 4) <> 0 then
        None
    else
        match selectMem dev setup.Index with
        | None -> None
        | Some mem ->
            let baseAddr = int setup.Value
            let len = int setup.Length
            let byteEn = byte (setup.Index &&& 0xFFus)
            let out = Array.zeroCreate<byte> len
            for i = 0 to len - 1 do
                if isByteEnabled byteEn len i then
                    out.[i] <- mem.[baseAddr + i]
            Some out

let fakeControlOut (dev: FakeR8152Device) (tx: RegTransfer) : bool =
    dev.ControlRequests <- dev.ControlRequests + 1
    let setup = tx.Setup
    if setup.RequestType <> USB_REQ_TYPE_VENDOR_DEV_OUT
       || setup.Request <> RTL8152_REQ_SET_REGS
       || (int setup.Value &&& 3) <> 0
       || int setup.Length <> tx.Data.Length
       || (tx.Data.Length % 4) <> 0 then
        false
    else
        match selectMem dev setup.Index with
        | None -> false
        | Some mem ->
            let baseAddr = int setup.Value
            let len = tx.Data.Length
            let byteEn = byte (setup.Index &&& 0xFFus)
            for i = 0 to len - 1 do
                if isByteEnabled byteEn len i then
                    let addr = baseAddr + i
                    mem.[addr] <- tx.Data.[i]
                    if mem = dev.PlaMem && addr = int PLA_CR && (tx.Data.[i] &&& CR_RST) <> 0uy then
                        dev.ResetCount <- dev.ResetCount + 1
                        // Simulate self-clearing reset bit
                        mem.[addr] <- tx.Data.[i] &&& (~~~CR_RST)
                    elif mem = dev.PlaMem && addr = int PLA_CRWECR then
                        dev.LastConfigUnlocked <- (tx.Data.[i] = CRWECR_CONFIG)
            true

let setFakePhyStatus (dev: FakeR8152Device) (phyStatus: uint16) =
    wrU16Le dev.PlaMem (int PLA_PHYSTATUS) phyStatus

// ============================================================================
// Test 1: Chip identification (VERSION parsing for RTL8152B / 8153 / 8156)
// ============================================================================

let testChipIdentification () =
    let cases =
        [ (RTL_VER_01, ChipRtl8152B, 1, 100, MAX_MTU_8152B, "RTL8152B")
          (RTL_VER_02, ChipRtl8152B, 2, 100, MAX_MTU_8152B, "RTL8152B")
          (RTL_VER_07, ChipRtl8152B, 3, 100, MAX_MTU_8152B, "RTL8152B")
          (RTL_VER_03, ChipRtl8153,  1, 1000, MAX_MTU_8153, "RTL8153")
          (RTL_VER_04, ChipRtl8153,  2, 1000, MAX_MTU_8153, "RTL8153")
          (RTL_VER_05, ChipRtl8153,  3, 1000, MAX_MTU_8153, "RTL8153")
          (RTL_VER_06, ChipRtl8153,  4, 1000, MAX_MTU_8153, "RTL8153")
          (RTL_VER_08, ChipRtl8153B, 1, 1000, MAX_MTU_8153, "RTL8153B")
          (RTL_VER_09, ChipRtl8153B, 2, 1000, MAX_MTU_8153, "RTL8153B")
          (RTL_VER_14, ChipRtl8153C, 1, 1000, MAX_MTU_8153, "RTL8153C")
          (RTL_VER_10, ChipRtl8156,  1, 2500, MAX_MTU_8156, "RTL8156")
          (RTL_VER_11, ChipRtl8156,  2, 2500, MAX_MTU_8156, "RTL8156")
          (RTL_VER_12, ChipRtl8156B, 1, 2500, MAX_MTU_8156, "RTL8156B")
          (RTL_VER_13, ChipRtl8156B, 2, 2500, MAX_MTU_8156, "RTL8156B")
          (RTL_VER_15, ChipRtl8156B, 3, 2500, MAX_MTU_8156, "RTL8156B") ]
    for (ver, expectedFam, expectedRev, expectedSpeed, expectedMtu, expectedName) in cases do
        // Set non-version noise bits in lower 16 bits and unmasked upper bits (0x830F)
        let tcr0 = ((ver ||| 0x830Fu) <<< 16) ||| 0xABCDu
        match checkOk (sprintf "identifyChip %s rev %d" expectedName expectedRev) (identifyChip tcr0) with
        | Some info ->
            checkEq "chip family" expectedFam info.Family
            checkEq "chip rawVersion" ver info.RawVersion
            checkEq "chip revision" expectedRev info.Revision
            checkEq "chip maxSpeed" expectedSpeed info.MaxSpeedMbps
            checkEq "chip maxMtu" expectedMtu info.MaxMtu
            checkEq "chip name" expectedName (chipName info.Family)
        | None -> ()
    checkErr "unknown chip version 0x0000" ErrUnknownChipVersion (identifyChip 0x00001234u)
    checkErr "unknown chip version 0x7C00" ErrUnknownChipVersion (identifyChip 0x7C000000u)

    // Roundtrip version read via fake device
    let dev = createFakeDevice ((RTL_VER_13 <<< 16) ||| 0x00FFu) [| 0x00uy; 0xE0uy; 0x4Cuy; 0x81uy; 0x56uy; 0xB2uy |]
    let setup = makeReadVersion ()
    checkEq "readVersion reqType" USB_REQ_TYPE_VENDOR_DEV_IN setup.RequestType
    checkEq "readVersion req" RTL8152_REQ_GET_REGS setup.Request
    checkEq "readVersion value" PLA_TCR0 setup.Value
    checkEq "readVersion index" (MCU_TYPE_PLA ||| 0x00FFus) setup.Index
    checkEq "readVersion len" 4us setup.Length
    match fakeControlIn dev setup with
    | Some wire ->
        match checkOk "identifyChip from fake device" (identifyChip (rdU32Le wire 0)) with
        | Some info -> checkEq "fake device chip family" ChipRtl8156B info.Family
        | None -> ()
    | None -> check "fakeControlIn readVersion returned Some" false

// ============================================================================
// Test 2: Vendor control framing, byte-enable masks & PLA/USB isolation
// ============================================================================

let testVendorControlTransfers () =
    // Byte enable matrix
    checkEq "be off=0 len=1" (R8152Ok 0x11uy) (computeByteEnable 0 1)
    checkEq "be off=1 len=1" (R8152Ok 0x22uy) (computeByteEnable 1 1)
    checkEq "be off=2 len=1" (R8152Ok 0x44uy) (computeByteEnable 2 1)
    checkEq "be off=3 len=1" (R8152Ok 0x88uy) (computeByteEnable 3 1)
    checkEq "be off=0 len=2" (R8152Ok 0x33uy) (computeByteEnable 0 2)
    checkEq "be off=1 len=2" (R8152Ok 0x66uy) (computeByteEnable 1 2)
    checkEq "be off=2 len=2" (R8152Ok 0xCCuy) (computeByteEnable 2 2)
    checkEq "be off=0 len=4" (R8152Ok 0xFFuy) (computeByteEnable 0 4)
    checkEq "be off=0 len=6" (R8152Ok BYTE_EN_SIX_BYTES) (computeByteEnable 0 6)
    checkEq "be off=0 len=8" (R8152Ok 0xFFuy) (computeByteEnable 0 8)
    checkEq "be off=2 len=6" (R8152Ok 0xFCuy) (computeByteEnable 2 6)
    checkEq "be off=1 len=4" (R8152Ok 0x1Euy) (computeByteEnable 1 4)

    // Invalid byte enables & raw transfers
    check "validateByteEnable zero" (not (validateByteEnable 0x00uy 4))
    check "validateByteEnable gap 4B" (not (validateByteEnable 0x55uy 4))
    check "validateByteEnable asymmetric 4B" (not (validateByteEnable 0x31uy 4))
    check "validateByteEnable missing end nibble" (not (validateByteEnable 0x0Fuy 8))
    check "validateByteEnable bad start anchor 8B" (not (validateByteEnable 0x17uy 8))
    check "validateByteEnable unaligned len" (not (validateByteEnable 0xFFuy 6))
    check "validateByteEnable zero len" (not (validateByteEnable 0xFFuy 0))
    check "validateByteEnable oversize len" (not (validateByteEnable 0xFFuy 128))

    checkErr "bad MCU type read" ErrInvalidMcuType (makeRegReadSetup 0x0200us 0xC000us 4)
    checkErr "bad MCU type write" ErrInvalidMcuType (makeRegWrite 0x0200us 0xC000us [| 1uy; 2uy; 3uy; 4uy |])
    checkErr "misaligned raw addr read" ErrMisalignedAddress (makeRegReadRaw MCU_TYPE_PLA 0xC002us 0x33uy 4)
    checkErr "misaligned raw addr write" ErrMisalignedAddress (makeRegWriteRaw MCU_TYPE_PLA 0xC001us 0x22uy [| 0uy; 1uy; 0uy; 0uy |])
    checkErr "bad byte enable raw read" ErrBadByteEnable (makeRegReadRaw MCU_TYPE_PLA 0xC000us 0x05uy 4)
    checkErr "bad byte enable raw write" ErrBadByteEnable (makeRegWriteRaw MCU_TYPE_USB 0xD808us 0x00uy [| 0uy; 0uy; 0uy; 0uy |])
    checkErr "zero len read" ErrInvalidLength (makeRegReadSetup MCU_TYPE_PLA 0xC000us 0)
    checkErr "oversize len read" ErrInvalidLength (makeRegReadSetup MCU_TYPE_PLA 0xC000us 68)
    checkErr "empty write" ErrInvalidLength (makeRegWrite MCU_TYPE_PLA 0xC000us [||])
    checkErr "addr wrap read" ErrInvalidLength (makeRegReadSetup MCU_TYPE_PLA 0xFFFEus 4)
    checkErr "extractRegReadBytes short" ErrBufferTooShort (extractRegReadBytes 2 4 [| 1uy; 2uy; 3uy; 4uy |])

    // Partial-lane write preserves neighbor bytes; PLA and USB spaces are isolated
    let dev = createFakeDevice (RTL_VER_05 <<< 16) [| 0x00uy; 0xE0uy; 0x4Cuy; 0x53uy; 0x00uy; 0x01uy |]
    wrU32Le dev.PlaMem 0xD000 0x44332211u
    wrU32Le dev.UsbMem 0xD000 0xDDCCBBAAu

    match checkOk "PLA single-byte write at off=1" (makeRegWrite MCU_TYPE_PLA 0xD001us [| 0x99uy |]) with
    | Some tx ->
        checkEq "tx aligned addr" 0xD000us tx.Setup.Value
        checkEq "tx index" (MCU_TYPE_PLA ||| 0x0022us) tx.Setup.Index
        check "fakeControlOut PLA byte" (fakeControlOut dev tx)
        checkEq "PLA dword preserves neighbors" 0x44339911u (rdU32Le dev.PlaMem 0xD000)
        checkEq "USB dword untouched" 0xDDCCBBAAu (rdU32Le dev.UsbMem 0xD000)
    | None -> ()

    match checkOk "USB word write at off=2" (makeRegWrite MCU_TYPE_USB 0xD002us [| 0xEFuy; 0xBEuy |]) with
    | Some tx ->
        checkEq "usb tx index" (MCU_TYPE_USB ||| 0x00CCus) tx.Setup.Index
        check "fakeControlOut USB word" (fakeControlOut dev tx)
        checkEq "USB dword updated upper half" 0xBEEFBBAAu (rdU32Le dev.UsbMem 0xD000)
        checkEq "PLA dword untouched" 0x44339911u (rdU32Le dev.PlaMem 0xD000)
    | None -> ()

    match checkOk "USB word readback" (makeRegReadSetup MCU_TYPE_USB 0xD002us 2) with
    | Some setup ->
        match fakeControlIn dev setup with
        | Some wire ->
            match checkOk "extract USB word" (extractRegReadBytes 2 2 wire) with
            | Some bytes -> checkEq "USB word value" [| 0xEFuy; 0xBEuy |] bytes
            | None -> ()
        | None -> check "fakeControlIn USB word Some" false
    | None -> ()

    // Cross-dword 6-byte write at offset 2
    let payload6 = [| 0xA1uy; 0xA2uy; 0xA3uy; 0xA4uy; 0xA5uy; 0xA6uy |]
    match checkOk "PLA cross-dword 6B write" (makeRegWrite MCU_TYPE_PLA 0xD102us payload6) with
    | Some tx ->
        checkEq "cross-dword aligned addr" 0xD100us tx.Setup.Value
        checkEq "cross-dword len" 8us tx.Setup.Length
        checkEq "cross-dword index" (MCU_TYPE_PLA ||| 0x00FCus) tx.Setup.Index
        check "fakeControlOut cross-dword" (fakeControlOut dev tx)
        match checkOk "PLA cross-dword 6B read" (makeRegReadSetup MCU_TYPE_PLA 0xD102us 6) with
        | Some setup ->
            match fakeControlIn dev setup with
            | Some wire ->
                match checkOk "extract cross-dword 6B" (extractRegReadBytes 2 6 wire) with
                | Some out -> checkEq "cross-dword roundtrip" payload6 out
                | None -> ()
            | None -> check "fakeControlIn cross-dword Some" false
        | None -> ()
    | None -> ()

// ============================================================================
// Test 3: MAC address read & validation
// ============================================================================

let testMacAddress () =
    let mac = [| 0x00uy; 0xE0uy; 0x4Cuy; 0x81uy; 0x56uy; 0x42uy |]
    let dev = createFakeDevice (RTL_VER_12 <<< 16) mac
    let setup = makeReadMac ()
    checkEq "readMac value" PLA_IDR setup.Value
    checkEq "readMac index" (MCU_TYPE_PLA ||| uint16 (int BYTE_EN_SIX_BYTES)) setup.Index
    checkEq "readMac len" 8us setup.Length
    match fakeControlIn dev setup with
    | Some wire ->
        match checkOk "parseMacFromReg valid" (parseMacFromReg wire) with
        | Some got ->
            checkEq "mac bytes" mac got
            checkEq "formatMac" "00:E0:4C:81:56:42" (formatMac got)
        | None -> ()
    | None -> check "fakeControlIn readMac Some" false

    checkErr "mac too short" ErrBufferTooShort (parseMacFromReg [| 0x00uy; 0x11uy; 0x22uy |])
    checkErr "mac all zero" ErrInvalidMac (parseMacFromReg (Array.zeroCreate<byte> 6))
    checkErr "mac multicast" ErrInvalidMac (parseMacFromReg [| 0x01uy; 0x00uy; 0x5Euy; 0x00uy; 0x00uy; 0x01uy |])
    checkErr "mac broadcast" ErrInvalidMac (parseMacFromReg [| 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |])
    checkEq "formatMac invalid len" "" (formatMac [| 1uy; 2uy |])

// ============================================================================
// Test 4: RX filter configuration (PLA_RCR)
// ============================================================================

let testRxFilter () =
    let dev = createFakeDevice (RTL_VER_08 <<< 16) [| 0x00uy; 0xE0uy; 0x4Cuy; 0x53uy; 0xBBuy; 0x01uy |]
    let promiscAll =
        { Promiscuous = true
          Unicast = true
          Multicast = true
          Broadcast = true
          FlowControl = true }
    let encoded = encodeRxFilter promiscAll
    checkEq "rcr promisc all" (RCR_AAP ||| RCR_APM ||| RCR_AM ||| RCR_AB ||| RCR_ACPT_FLOW) encoded
    checkEq "rcr decode roundtrip" promiscAll (decodeRxFilter encoded)

    match checkOk "makeWriteRxFilter" (makeWriteRxFilter promiscAll) with
    | Some tx ->
        check "fakeControlOut RCR" (fakeControlOut dev tx)
        match fakeControlIn dev (makeReadRxFilter ()) with
        | Some wire ->
            checkEq "RCR readback" encoded (rdU32Le wire 0)
        | None -> check "fakeControlIn RCR Some" false
    | None -> ()

    let normal = defaultRxFilter ()
    checkEq "default filter bits" (RCR_APM ||| RCR_AB) (encodeRxFilter normal)
    checkErr "invalid RCR reserved bit" ErrInvalidFilter (makeWriteRxFilterMask 0x00000100u)

// ============================================================================
// Test 5: Link speed & duplex decode (PLA_PHYSTATUS 10/100/1000/2500 + down)
// ============================================================================

let testPhyStatus () =
    let c8152 =
        match identifyChip (RTL_VER_01 <<< 16) with R8152Ok c -> c | _ -> failwith "8152"
    let c8153 =
        match identifyChip (RTL_VER_05 <<< 16) with R8152Ok c -> c | _ -> failwith "8153"
    let c8156 =
        match identifyChip (RTL_VER_12 <<< 16) with R8152Ok c -> c | _ -> failwith "8156"

    let dev = createFakeDevice (RTL_VER_12 <<< 16) [| 0x00uy; 0xE0uy; 0x4Cuy; 0x81uy; 0x56uy; 0x99uy |]
    let phySetup = makeReadPhyStatus ()
    checkEq "readPhyStatus value" PLA_PHYSTATUS phySetup.Value
    checkEq "readPhyStatus len" 4us phySetup.Length

    // Link down ignores stray speed bits
    setFakePhyStatus dev (PHYSTATUS_1000M ||| PHYSTATUS_FULL_DUP)
    match fakeControlIn dev phySetup with
    | Some wire ->
        match checkOk "phy link down" (decodePhyStatus c8156 (rdU16Le wire 0)) with
        | Some ls ->
            check "link down false" (not ls.LinkUp)
            checkEq "link down speed" 0 ls.SpeedMbps
            check "link down duplex false" (not ls.FullDuplex)
        | None -> ()
    | None -> check "fakeControlIn phy down" false

    // 10M HD, 100M FD, 1000M FD+FC, 2500M FD+FC
    match checkOk "10M HD" (decodePhyStatus c8152 (PHYSTATUS_LINK ||| PHYSTATUS_10M)) with
    | Some ls ->
        check "10M up" ls.LinkUp
        checkEq "10M speed" 10 ls.SpeedMbps
        check "10M half duplex" (not ls.FullDuplex)
    | None -> ()

    match checkOk "100M FD" (decodePhyStatus c8152 (PHYSTATUS_LINK ||| PHYSTATUS_100M ||| PHYSTATUS_FULL_DUP)) with
    | Some ls ->
        check "100M up" ls.LinkUp
        checkEq "100M speed" 100 ls.SpeedMbps
        check "100M full duplex" ls.FullDuplex
    | None -> ()

    match checkOk "1000M FD FC" (decodePhyStatus c8153 (PHYSTATUS_LINK ||| PHYSTATUS_1000M ||| PHYSTATUS_FULL_DUP ||| PHYSTATUS_RX_FLOW ||| PHYSTATUS_TX_FLOW)) with
    | Some ls ->
        checkEq "1000M speed" 1000 ls.SpeedMbps
        check "1000M FD" ls.FullDuplex
        check "1000M RxFC" ls.RxFlowControl
        check "1000M TxFC" ls.TxFlowControl
    | None -> ()

    setFakePhyStatus dev (PHYSTATUS_LINK ||| PHYSTATUS_2500M ||| PHYSTATUS_FULL_DUP ||| PHYSTATUS_RX_FLOW)
    match fakeControlIn dev phySetup with
    | Some wire ->
        match checkOk "2500M FD via fake device" (decodePhyStatus c8156 (rdU16Le wire 0)) with
        | Some ls ->
            checkEq "2500M speed" 2500 ls.SpeedMbps
            check "2500M FD" ls.FullDuplex
            check "2500M RxFC" ls.RxFlowControl
            check "2500M TxFC false" (not ls.TxFlowControl)
        | None -> ()
    | None -> check "fakeControlIn phy 2500" false

    // Fail-closed invalid speed combinations
    checkErr "8152B rejects 1000M" ErrInvalidLinkSpeed (decodePhyStatus c8152 (PHYSTATUS_LINK ||| PHYSTATUS_1000M ||| PHYSTATUS_FULL_DUP))
    checkErr "8152B rejects 2500M" ErrInvalidLinkSpeed (decodePhyStatus c8152 (PHYSTATUS_LINK ||| PHYSTATUS_2500M ||| PHYSTATUS_FULL_DUP))
    checkErr "8153 rejects 2500M" ErrInvalidLinkSpeed (decodePhyStatus c8153 (PHYSTATUS_LINK ||| PHYSTATUS_2500M ||| PHYSTATUS_FULL_DUP))
    checkErr "link up no speed" ErrInvalidLinkSpeed (decodePhyStatus c8156 (PHYSTATUS_LINK ||| PHYSTATUS_FULL_DUP))
    checkErr "link up conflicting speeds" ErrInvalidLinkSpeed (decodePhyStatus c8156 (PHYSTATUS_LINK ||| PHYSTATUS_100M ||| PHYSTATUS_1000M))

// ============================================================================
// Test 6: MTU / PLA_RMS programming & init/reset sequence
// ============================================================================

let testMtuInitAndReset () =
    let mac = [| 0x02uy; 0x15uy; 0x20uy; 0x30uy; 0x40uy; 0x50uy |]
    let c8152 =
        match identifyChip (RTL_VER_02 <<< 16) with R8152Ok c -> c | _ -> failwith "8152"
    let c8156 =
        match identifyChip (RTL_VER_10 <<< 16) with R8152Ok c -> c | _ -> failwith "8156"

    checkEq "computeRms 1500 no vlan" 1518 (computeRms 1500 false)
    checkEq "computeRms 1500 vlan" 1522 (computeRms 1500 true)
    checkErr "mtu below min" ErrInvalidMtu (makeWriteMtu c8156 67 false)
    checkErr "8152B rejects jumbo" ErrInvalidMtu (makeWriteMtu c8152 1501 false)
    checkErr "8156 rejects > 9216" ErrInvalidMtu (makeWriteMtu c8156 9217 false)

    let dev = createFakeDevice (RTL_VER_10 <<< 16) mac
    let filter = { defaultRxFilter () with Multicast = true }
    match checkOk "makeInitSequence 9000" (makeInitSequence c8156 9000 true filter) with
    | Some seq ->
        checkEq "init seq len" 6 seq.Length
        for step in seq do
            check "exec init step" (fakeControlOut dev step)
        checkEq "fake device reset count" 1 dev.ResetCount
        check "config locked after init" (not dev.LastConfigUnlocked)
        match fakeControlIn dev (makeReadRms ()) with
        | Some wire ->
            match checkOk "extract RMS" (extractRegReadBytes 2 2 wire) with
            | Some rmsBytes -> checkEq "RMS = 9022" 9022us (rdU16Le rmsBytes 0)
            | None -> ()
        | None -> check "fakeControlIn RMS" false
        match fakeControlIn dev (makeReadPlaCr ()) with
        | Some wire ->
            match checkOk "extract PLA_CR" (extractRegReadBytes 3 1 wire) with
            | Some crBytes ->
                checkEq "CR_RE | CR_TE set" (CR_RE ||| CR_TE) crBytes.[0]
                check "reset complete" (isResetComplete crBytes.[0])
            | None -> ()
        | None -> check "fakeControlIn PLA_CR" false
    | None -> ()

    // Stateful reset & recovery
    match checkOk "createState 8156" (createState c8156 mac) with
    | Some st ->
        checkOk "enable rx+tx" (applyEnable st true true) |> ignore
        checkOk "link up 2500" (applyPhyStatus st (PHYSTATUS_LINK ||| PHYSTATUS_2500M ||| PHYSTATUS_FULL_DUP)) |> ignore
        let rstTx = beginReset st
        check "reset pending" st.ResetPending
        check "enables cleared on reset" (not st.EnabledRx && not st.EnabledTx)
        check "link cleared on reset" (not st.Link.LinkUp)
        checkEq "link flaps incremented" 1L st.Stats.LinkFlaps
        checkEq "resets incremented" 1L st.Stats.Resets
        check "exec reset cmd" (fakeControlOut dev rstTx)
        checkErr "completeReset rejects CR_RST set" ErrInvalidState (completeReset st CR_RST)
        checkErr "applyEnable blocked while reset pending" ErrInvalidState (applyEnable st true true)
        checkErr "applyRxFilter blocked while reset pending" ErrInvalidState (applyRxFilter st filter)
        checkErr "applyMtu blocked while reset pending" ErrInvalidState (applyMtu st 1500 false)
        let f = [| mkEthFrame 0xFFuy 0x02uy 0x0800us 46 1 |]
        checkErr "TX blocked while reset pending" ErrInvalidState (transmitBatch st f [| defaultTxOffload () |])
        checkEq "TX drops counted on reset" 1L st.Stats.TxDrops
        checkOk "completeReset succeeds" (completeReset st 0uy) |> ignore
        checkErr "completeReset when not pending" ErrInvalidState (completeReset st 0uy)
        checkOk "re-enable after reset" (applyEnable st true true) |> ignore
        checkOk "re-link 1000M" (applyPhyStatus st (PHYSTATUS_LINK ||| PHYSTATUS_1000M ||| PHYSTATUS_FULL_DUP)) |> ignore
        checkOk "TX succeeds after recovery" (transmitBatch st f [| defaultTxOffload () |]) |> ignore
        checkEq "TX frames = 1 after recovery" 1L st.Stats.TxFrames
    | None -> ()

// ============================================================================
// Test 7: TX/RX descriptors, aggregation, alignment, VLAN tags & checksums
// ============================================================================

let testTxRxDescriptorsAndAggregation () =
    let mac = [| 0x02uy; 0xAAuy; 0xBBuy; 0xCCuy; 0xDDuy; 0xEEuy |]
    let c8156 =
        match identifyChip (RTL_VER_12 <<< 16) with R8152Ok c -> c | _ -> failwith "8156"

    // TX batch with odd frame sizes (4-byte alignment), checksum offloads & VLAN
    let f0 = mkEthFrame 0x11uy 0x02uy 0x0800us 46 10   // 60B -> desc+60=68 (aligned)
    let f1 = mkEthFrame 0x22uy 0x02uy 0x0800us 47 20   // 61B -> desc+61=69 -> pad to 72
    let f2 = mkEthFrame 0x33uy 0x02uy 0x86DDus 48 30   // 62B -> desc+62=70 -> pad to 72
    let f3 = mkEthFrame 0x44uy 0x02uy 0x0800us 1500 40 // 1514B -> desc+1514=1522 -> pad to 1524
    let o0 = { defaultTxOffload () with Ipv4Csum = true; TcpCsum = true; TcpHdrOffset = 34; VlanTag = Some 0x1234us }
    let o1 = defaultTxOffload ()
    let o2 = { defaultTxOffload () with Ipv6Csum = true; UdpCsum = true; TcpHdrOffset = 54; VlanTag = Some 0x0064us }
    let o3 = { defaultTxOffload () with Ipv4Csum = true }

    match checkOk "encodeTxBatch 4 frames" (encodeTxBatch 1500 32 [| f0; f1; f2; f3 |] [| o0; o1; o2; o3 |]) with
    | Some txBuf ->
        let expectedLen = 68 + 72 + 72 + 1524
        checkEq "tx batch aligned total len" expectedLen txBuf.Length
        // Verify raw wire byte-swapped VLAN TCI in opts2 of descriptor 0
        let rawOpts2 = rdU32Le txBuf 4
        check "tx raw VLAN bit set" ((rawOpts2 &&& TX_VLAN_TAG) <> 0u)
        checkEq "tx raw VLAN TCI byte-swapped" (bswap16 0x1234us) (uint16 (rawOpts2 &&& 0xFFFFu))
        match checkOk "decodeTxBatch 4 frames" (decodeTxBatch 1500 32 txBuf) with
        | Some decoded ->
            checkEq "tx decoded count" 4 decoded.Length
            checkEq "tx f0 bytes" f0 decoded.[0].Frame
            checkEq "tx f1 bytes" f1 decoded.[1].Frame
            checkEq "tx f2 bytes" f2 decoded.[2].Frame
            checkEq "tx f3 bytes" f3 decoded.[3].Frame
            check "tx f0 ipv4+tcp csum" (decoded.[0].Desc.Offload.Ipv4Csum && decoded.[0].Desc.Offload.TcpCsum)
            checkEq "tx f0 tcpho" 34 decoded.[0].Desc.Offload.TcpHdrOffset
            checkEq "tx f0 vlan" (Some 0x1234us) decoded.[0].Desc.Offload.VlanTag
            check "tx f2 ipv6+udp csum" (decoded.[2].Desc.Offload.Ipv6Csum && decoded.[2].Desc.Offload.UdpCsum)
            checkEq "tx f2 tcpho" 54 decoded.[2].Desc.Offload.TcpHdrOffset
            checkEq "tx f2 vlan" (Some 0x0064us) decoded.[2].Desc.Offload.VlanTag
        | None -> ()
        // Exact unpadded final single TX frame accepted
        let singleTx = Array.sub txBuf 0 (TX_DESC_LEN + f0.Length)
        match checkOk "decodeTxBatch exact unpadded" (decodeTxBatch 1500 4 singleTx) with
        | Some decoded -> checkEq "single tx unpadded len" f0.Length decoded.[0].Frame.Length
        | None -> ()
        // Unpadded frame followed by partial alignment pad rejected
        let oddTx = Array.sub txBuf 68 (TX_DESC_LEN + f1.Length + 1)
        checkErr "decodeTxBatch partial align pad" ErrMisalignedFrame (decodeTxBatch 1500 4 oddTx)
    | None -> ()

    // RX batch with odd lengths (8-byte alignment), VLAN tags & checksum flags
    let r0 = mkEthFrame 0x02uy 0x55uy 0x0800us 46 100   // +4 FCS = 64 -> 24+64=88 (aligned)
    let r1 = mkEthFrame 0x02uy 0x66uy 0x0800us 47 110   // +4 FCS = 65 -> 24+65=89 -> pad to 96
    let r2 = mkEthFrame 0x02uy 0x77uy 0x86DDus 51 120   // +4 FCS = 69 -> 24+69=93 -> pad to 96
    let r3 = mkEthFrame 0x02uy 0x88uy 0x0800us 1500 130 // +4 FCS = 1518 -> 24+1518=1542 -> pad to 1544
    let rxInputs =
        [| { Frame = r0; CrcError = false; Csum = { defaultRxCsum () with Ipv4Ok = true; TcpOk = true }; VlanTag = Some 0xABCDus }
           { Frame = r1; CrcError = false; Csum = { defaultRxCsum () with Ipv4Ok = true; IpFail = true; UdpFail = true }; VlanTag = None }
           { Frame = r2; CrcError = false; Csum = { defaultRxCsum () with Ipv6Ok = true; UdpOk = true }; VlanTag = Some 0x0123us }
           { Frame = r3; CrcError = false; Csum = { defaultRxCsum () with Ipv4Ok = true; TcpFail = true }; VlanTag = None } |]
    match checkOk "encodeRxBatch 4 frames" (encodeRxBatch 1500 64 rxInputs true) with
    | Some rxBuf ->
        let expectedLen = 88 + 96 + 96 + 1544
        checkEq "rx batch aligned total len" expectedLen rxBuf.Length
        // Verify raw wire byte-swapped VLAN TCI in opts3 of descriptor 0
        let rawOpts3 = rdU32Le rxBuf 8
        check "rx raw VLAN bit set" ((rawOpts3 &&& RX_VLAN_TAG) <> 0u)
        checkEq "rx raw VLAN TCI byte-swapped" (bswap16 0xABCDus) (uint16 (rawOpts3 &&& 0xFFFFu))

        match checkOk "createState rx test" (createState c8156 mac) with
        | Some st ->
            checkOk "enable rx+tx" (applyEnable st true true) |> ignore
            checkOk "link up 2500" (applyPhyStatus st (PHYSTATUS_LINK ||| PHYSTATUS_2500M ||| PHYSTATUS_FULL_DUP)) |> ignore
            match checkOk "receiveBatch stripFcs=true" (receiveBatch st true rxBuf) with
            | Some decoded ->
                checkEq "rx decoded count" 4 decoded.Length
                checkEq "rx r0 bytes" r0 decoded.[0].Frame
                checkEq "rx r1 bytes" r1 decoded.[1].Frame
                checkEq "rx r2 bytes" r2 decoded.[2].Frame
                checkEq "rx r3 bytes" r3 decoded.[3].Frame
                check "rx r0 no fcs" (not decoded.[0].FrameHasFcs)
                checkEq "rx r0 vlan" (Some 0xABCDus) decoded.[0].Desc.VlanTag
                check "rx r0 csum ok" (decoded.[0].Desc.Csum.Ipv4Ok && decoded.[0].Desc.Csum.TcpOk)
                check "rx r1 ip+udp fail" (decoded.[1].Desc.Csum.IpFail && decoded.[1].Desc.Csum.UdpFail)
                checkEq "rx r2 vlan" (Some 0x0123us) decoded.[2].Desc.VlanTag
                check "rx r2 ipv6+udp ok" (decoded.[2].Desc.Csum.Ipv6Ok && decoded.[2].Desc.Csum.UdpOk)
                check "rx r3 tcp fail" decoded.[3].Desc.Csum.TcpFail
                checkEq "stats RxBatches" 1L st.Stats.RxBatches
                checkEq "stats RxFrames" 4L st.Stats.RxFrames
                checkEq "stats RxBytes" (int64 (r0.Length + r1.Length + r2.Length + r3.Length)) st.Stats.RxBytes
                checkEq "stats VlanTaggedRx" 2L st.Stats.VlanTaggedRx
                checkEq "stats CsumErrors" 2L st.Stats.CsumErrors
                checkEq "stats CrcErrors" 0L st.Stats.CrcErrors
            | None -> ()

            // Retain FCS mode
            match checkOk "decodeRxBatch stripFcs=false" (decodeRxBatch 1500 64 false rxBuf) with
            | Some decoded ->
                check "rx has fcs" decoded.[0].FrameHasFcs
                checkEq "rx r0 len with fcs" (r0.Length + 4) decoded.[0].Frame.Length
            | None -> ()

            // Exact unpadded final RX frame accepted
            let unpaddedRx = Array.sub rxBuf 88 (RX_DESC_LEN + r1.Length + 4)
            match checkOk "decodeRxBatch exact unpadded" (decodeRxBatch 1500 64 true unpaddedRx) with
            | Some decoded -> checkEq "unpadded rx frame len" r1.Length decoded.[0].Frame.Length
            | None -> ()

            // Partial alignment pad rejected
            let partialPadRx = Array.sub rxBuf 88 (RX_DESC_LEN + r1.Length + 4 + 3)
            checkErr "decodeRxBatch partial align pad" ErrMisalignedFrame (decodeRxBatch 1500 64 true partialPadRx)
        | None -> ()
    | None -> ()

// ============================================================================
// Test 8: Fail-closed error handling, MTU overflow & stats
// ============================================================================

let testFailClosedAndStats () =
    let mac = [| 0x02uy; 0x52uy; 0x00uy; 0x00uy; 0x00uy; 0x01uy |]
    let c8152 =
        match identifyChip (RTL_VER_07 <<< 16) with R8152Ok c -> c | _ -> failwith "8152"
    let c8153 =
        match identifyChip (RTL_VER_06 <<< 16) with R8152Ok c -> c | _ -> failwith "8153"

    // Link down / disabled drops
    match checkOk "createState 8152" (createState c8152 mac) with
    | Some st ->
        let f = mkEthFrame 0xFFuy 0x02uy 0x0800us 46 1
        let rxGood =
            match encodeRxBatch 1500 10 [| { Frame = f; CrcError = false; Csum = defaultRxCsum (); VlanTag = None } |] true with
            | R8152Ok b -> b
            | R8152Err e -> failwithf "encodeRxBatch failed: %A" e
        checkErr "TX disabled drop" ErrNotEnabled (transmitBatch st [| f; f |] [| defaultTxOffload (); defaultTxOffload () |])
        checkErr "RX disabled drop" ErrNotEnabled (receiveBatch st true rxGood)
        checkEq "TX drops = 2" 2L st.Stats.TxDrops
        checkEq "RX drops = 1" 1L st.Stats.RxDrops

        checkOk "enable rx+tx" (applyEnable st true true) |> ignore
        checkErr "TX link down drop" ErrLinkDown (transmitBatch st [| f |] [| defaultTxOffload () |])
        checkErr "RX link down drop" ErrLinkDown (receiveBatch st true rxGood)
        checkEq "TX drops = 3" 3L st.Stats.TxDrops
        checkEq "RX drops = 2" 2L st.Stats.RxDrops

        // Bring link up, test CRC error & malformed descriptor tracking
        checkOk "link up 100M" (applyPhyStatus st (PHYSTATUS_LINK ||| PHYSTATUS_100M ||| PHYSTATUS_FULL_DUP)) |> ignore
        let rxCrc =
            match encodeRxBatch 1500 10 [| { Frame = f; CrcError = true; Csum = defaultRxCsum (); VlanTag = None } |] true with
            | R8152Ok b -> b
            | R8152Err e -> failwithf "encodeRxBatch crc failed: %A" e
        checkErr "RX CRC error rejected" ErrRxCrcError (receiveBatch st true rxCrc)
        checkEq "stats CrcErrors = 1" 1L st.Stats.CrcErrors
        checkEq "stats RxDrops = 3" 3L st.Stats.RxDrops

        let truncRx = Array.sub rxGood 0 (RX_DESC_LEN + 10)
        checkErr "RX truncated payload" ErrBufferTooShort (receiveBatch st true truncRx)
        checkEq "stats MalformedDescs = 1" 1L st.Stats.MalformedDescs
        checkEq "stats RxDrops = 4" 4L st.Stats.RxDrops

        checkErr "RX truncated desc" ErrBufferTooShort (receiveBatch st true (Array.zeroCreate<byte> 12))
        checkEq "stats MalformedDescs = 2" 2L st.Stats.MalformedDescs

        // Trailing garbage smaller than RX_DESC_LEN
        let trailingGarbage = Array.append rxGood [| 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy |]
        checkErr "RX trailing short bytes" ErrBufferTooShort (receiveBatch st true trailingGarbage)

        // RX packet length too short (< 18 bytes with FCS)
        let shortRx = Array.zeroCreate<byte> (RX_DESC_LEN + 16)
        wrU32Le shortRx 0 16u
        checkErr "RX packet length too short" ErrFrameTooShort (decodeRxBatch 1500 10 true shortRx)

        // MTU overflow on TX and RX
        let oversized = mkEthFrame 0xFFuy 0x02uy 0x0800us 1505 7 // 1519 > 1500+18=1518
        checkErr "TX MTU overflow" ErrFrameTooLarge (transmitBatch st [| oversized |] [| defaultTxOffload () |])
        let rxOver = Array.zeroCreate<byte> (RX_DESC_LEN + 1530)
        wrU32Le rxOver 0 1530u
        checkErr "RX MTU overflow" ErrFrameTooLarge (receiveBatch st true rxOver)

        // Shrinking MTU enforces smaller limit dynamically
        checkOk "shrink MTU to 500" (applyMtu st 500 false) |> ignore
        let medFrame = mkEthFrame 0xFFuy 0x02uy 0x0800us 600 9 // 614 > 518
        checkErr "TX exceeds shrunk MTU" ErrFrameTooLarge (transmitBatch st [| medFrame |] [| defaultTxOffload () |])
    | None -> ()

    // TX descriptor validation edge cases
    let validFrame = mkEthFrame 0xFFuy 0x02uy 0x0800us 46 2
    checkErr "TX empty batch" ErrNoFrames (encodeTxBatch 1500 4 [||] [||])
    checkErr "TX over agg limit" ErrTooManyFrames (encodeTxBatch 1500 2 (Array.create 3 validFrame) (Array.create 3 (defaultTxOffload ())))
    checkErr "TX offload count mismatch" ErrInvalidLength (encodeTxBatch 1500 4 [| validFrame |] [||])
    checkErr "TX frame too short" ErrFrameTooShort (encodeTxBatch 1500 4 [| Array.zeroCreate<byte> 10 |] [| defaultTxOffload () |])
    checkErr "TX missing FS" ErrBadTxDesc (encodeTxBatch 1500 4 [| validFrame |] [| { defaultTxOffload () with FirstSeg = false } |])
    checkErr "TX missing LS" ErrBadTxDesc (encodeTxBatch 1500 4 [| validFrame |] [| { defaultTxOffload () with LastSeg = false } |])
    checkErr "TX IPv4+IPv6 conflict" ErrBadTxDesc (encodeTxBatch 1500 4 [| validFrame |] [| { defaultTxOffload () with Ipv4Csum = true; Ipv6Csum = true } |])
    checkErr "TX TCP+UDP conflict" ErrBadTxDesc (encodeTxBatch 1500 4 [| validFrame |] [| { defaultTxOffload () with Ipv4Csum = true; TcpCsum = true; UdpCsum = true } |])
    checkErr "TX TCP without IP" ErrBadTxDesc (encodeTxBatch 1500 4 [| validFrame |] [| { defaultTxOffload () with TcpCsum = true } |])
    checkErr "TX bad TcpHdrOffset" ErrBadTxDesc (encodeTxBatch 1500 4 [| validFrame |] [| { defaultTxOffload () with Ipv4Csum = true; TcpCsum = true; TcpHdrOffset = 2048 } |])
    checkErr "TX decode empty" ErrNoFrames (decodeTxBatch 1500 4 [||])
    checkErr "TX decode short desc" ErrBufferTooShort (decodeTxBatch 1500 4 [| 1uy; 2uy; 3uy |])
    let zeroLenTx = Array.zeroCreate<byte> 68
    wrU32Le zeroLenTx 0 (TX_FS ||| TX_LS)
    checkErr "TX decode zero len" ErrBadTxDesc (decodeTxBatch 1500 4 zeroLenTx)
    checkErr "RX decode empty" ErrNoFrames (decodeRxBatch 1500 4 true [||])
    checkErr "RX empty encode" ErrNoFrames (encodeRxBatch 1500 4 [||] true)
    checkErr "RX over agg encode" ErrTooManyFrames (encodeRxBatch 1500 1 [| { Frame = validFrame; CrcError = false; Csum = defaultRxCsum (); VlanTag = None }; { Frame = validFrame; CrcError = false; Csum = defaultRxCsum (); VlanTag = None } |] true)

    // Jumbo frame roundtrip on RTL8153
    match checkOk "createState 8153 jumbo" (createState c8153 mac) with
    | Some st ->
        checkOk "enable 8153" (applyEnable st true true) |> ignore
        checkOk "link 1000M" (applyPhyStatus st (PHYSTATUS_LINK ||| PHYSTATUS_1000M ||| PHYSTATUS_FULL_DUP)) |> ignore
        checkOk "set jumbo MTU 9000" (applyMtu st 9000 true) |> ignore
        let jumbo = mkEthFrame 0x10uy 0x02uy 0x0800us 9000 55
        match checkOk "TX jumbo 9000" (transmitBatch st [| jumbo |] [| { defaultTxOffload () with VlanTag = Some 7us } |]) with
        | Some wire ->
            checkEq "stats VlanTaggedTx" 1L st.Stats.VlanTaggedTx
            match checkOk "decode TX jumbo" (decodeTxBatch 9000 16 wire) with
            | Some decoded ->
                checkEq "jumbo len" jumbo.Length decoded.[0].Frame.Length
                checkEq "jumbo vlan" (Some 7us) decoded.[0].Desc.Offload.VlanTag
            | None -> ()
        | None -> ()
    | None -> ()

// ============================================================================
// Run all test groups
// ============================================================================

testChipIdentification ()
testVendorControlTransfers ()
testMacAddress ()
testRxFilter ()
testPhyStatus ()
testMtuInitAndReset ()
testTxRxDescriptorsAndAggregation ()
testFailClosedAndStats ()

printfn "usb_r8152 tests: %d passed, %d failed" passed failed
if failed <> 0 then exit 1
