/// Real behavioral tests for the PCIe SDHCI 3.0 hardware model (`fakestorage`).
/// Exercises PCI config space, rbt-os `drivers/storage/sdhci.fs`-compatible enumeration and
/// PIO sequence, SDSC/SDHC state machines, single/multi-block PIO, SDMA with
/// boundary pause/resume, ADMA2 32-bit and 64-bit scatter-gather chains with
/// NOP/LINK/TRAN/INT/END descriptors, IRQ masking/W1C/INTx/MSI, hot-unplug
/// mid-transfer, write-protection, fault injection, and SW reset recovery.
module FakeStorage.Tests

open System
open FakeStorage

let mutable private passed = 0
let mutable private failed = 0

let private check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
        printfn "  ok   %s" name
    else
        failed <- failed + 1
        printfn "  FAIL %s" name

let private checkEq (name: string) (expected: 'a) (actual: 'a) =
    if expected = actual then
        passed <- passed + 1
        printfn "  ok   %s" name
    else
        failed <- failed + 1
        printfn "  FAIL %s (expected=%A actual=%A)" name expected actual

let private section (title: string) =
    printfn "\n[%s]" title

/// Capture sink for INTx level transitions and MSI writes.
type RecordingIrqSink() =
    let mutable intxLevel = false
    let intxEdges = ResizeArray<bool>()
    let msiEvents = ResizeArray<uint64 * uint32>()
    member _.IntxLevel = intxLevel
    member _.IntxEdges = intxEdges
    member _.MsiEvents = msiEvents
    member _.Clear() =
        intxEdges.Clear()
        msiEvents.Clear()
    interface ISdhciIrqSink with
        member _.SetIntx level =
            intxLevel <- level
            intxEdges.Add level
        member _.SendMsi (addr, data) =
            msiEvents.Add(addr, data)

/// Sparse/multi-region DMA memory (used to test 64-bit addresses > 4 GiB).
type RegionDmaMemory(regions: (uint64 * byte[]) list) =
    let find (addr: uint64) (count: int) =
        regions
        |> List.tryFind (fun (baseAddr, buf) ->
            count >= 0
            && addr >= baseAddr
            && (addr - baseAddr) <= uint64 buf.Length
            && uint64 count <= uint64 buf.Length - (addr - baseAddr))
    interface IDmaMemory with
        member _.Read(addr, dest, offset, count) =
            match find addr count with
            | Some (baseAddr, buf) when offset >= 0 && offset + count <= dest.Length ->
                Array.Copy(buf, int (addr - baseAddr), dest, offset, count)
                true
            | _ -> false
        member _.Write(addr, src, offset, count) =
            match find addr count with
            | Some (baseAddr, buf) when offset >= 0 && offset + count <= src.Length ->
                Array.Copy(src, offset, buf, int (addr - baseAddr), count)
                true
            | _ -> false

let private wrLe16 (buf: byte[]) off (v: uint16) =
    buf.[off]     <- byte (v &&& 0xFFus)
    buf.[off + 1] <- byte (v >>> 8)

let private wrLe32 (buf: byte[]) off (v: uint32) =
    buf.[off]     <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private wrLe64 (buf: byte[]) off (v: uint64) =
    wrLe32 buf off (uint32 (v &&& 0xFFFFFFFFUL))
    wrLe32 buf (off + 4) (uint32 (v >>> 32))

let private rdLe32 (buf: byte[]) off =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private writeAdma32Desc (buf: byte[]) off (attr: uint16) (len: uint16) (addr: uint32) =
    wrLe16 buf off attr
    wrLe16 buf (off + 2) len
    wrLe32 buf (off + 4) addr

let private writeAdma64Desc (buf: byte[]) off (attr: uint16) (len: uint16) (addr: uint64) =
    wrLe16 buf off attr
    wrLe16 buf (off + 2) len
    wrLe64 buf (off + 4) addr

let private makePattern (seed: byte) (len: int) : byte[] =
    let b = Array.zeroCreate<byte> len
    for i = 0 to len - 1 do
        b.[i] <- byte (((int seed) * 31 + i * 17 + (i >>> 8) * 13) &&& 0xFF)
    b

// Helper matching rbt-os `drivers/storage/sdhci.fs` sdClockEncode.
let private sdClockEncode (version: int) (baseKhz: int) (targetKhz: int) : int =
    if version < 0 || version > 5 || baseKhz <= 0 || targetKhz <= 0 then -1
    else
        let maxDiv = if version < 2 then 256 else 2046
        let mutable divisor = 1
        while divisor <= maxDiv && int64 divisor * int64 targetKhz < int64 baseKhz do
            if version < 2 then divisor <- divisor * 2
            elif divisor = 1 then divisor <- 2
            else divisor <- divisor + 2
        if divisor > maxDiv then -1
        else
            let half = divisor / 2
            ((half &&& 255) <<< 8) ||| ((half >>> 8) <<< 6) ||| 1

// Helper matching rbt-os `drivers/storage/sdhci.fs` sdParseCsd.
let private sdParseCsd (r3: uint32) (r2: uint32) (r1: uint32) (_r0: uint32) (highCapacity: bool) : int64 =
    let format = (r3 >>> 22) &&& 3u
    let readLen = (r2 >>> 8) &&& 15u
    if (r2 &&& 0x4000u) = 0u then 0L
    elif format = 1u && highCapacity && readLen = 9u then
        let size = (r1 >>> 8) &&& 0x3FFFFFu
        (int64 size + 1L) * 1024L
    elif format = 0u && not highCapacity && readLen >= 9u && readLen <= 11u then
        let size = ((r2 &&& 3u) <<< 10) ||| ((r1 >>> 22) &&& 1023u)
        let mult = (r1 >>> 7) &&& 7u
        (int64 size + 1L) <<< int (mult + readLen - 7u)
    else 0L

let private sdCsdWritable (r2: uint32) (r0: uint32) : bool =
    (r2 &&& 0x10000u) <> 0u && ((r0 >>> 14) &&& 15u) = 9u && (r0 &&& 0x30u) = 0u

let private sdParseCid (r3: uint32) (r2: uint32) (r1: uint32) (r0: uint32) =
    ignore r2
    let mid = int ((r3 >>> 16) &&& 0xFFu)
    let oid = int (r3 &&& 0xFFFFu)
    let psn = ((r1 &&& 0xFFFFu) <<< 16) ||| ((r0 >>> 16) &&& 0xFFFFu)
    (mid, oid, psn)

let private sendCmd (ctrl: SdhciController) (idx: int) (arg: uint32) (flags: uint16) (trns: uint16) =
    ctrl.Write16(SdhciReg.TRANSFER_MODE, trns)
    ctrl.Write32(SdhciReg.ARGUMENT, arg)
    ctrl.Write16(SdhciReg.COMMAND, SdhciCmd.make idx flags)

let private enableHost (ctrl: SdhciController) (busMaster: bool) =
    let cmd = PciCfg.CMD_MEM_SPACE ||| (if busMaster then PciCfg.CMD_BUS_MASTER else 0us)
    ctrl.PciWrite16(PciCfg.COMMAND, cmd)
    ctrl.Write8(SdhciReg.SW_RESET, SdhciReset.ALL)
    ctrl.Write32(SdhciReg.INT_ENABLE, 0x03FF01FFu)
    ctrl.Write32(SdhciReg.INT_SIGNAL_EN, 0u)
    ctrl.Write8(SdhciReg.TIMEOUT_CTRL, 0x0Euy)
    ctrl.Write8(SdhciReg.POWER_CTRL, SdhciPower.VDD_330)
    ctrl.Write8(SdhciReg.POWER_CTRL, SdhciPower.VDD_330 ||| SdhciPower.ON)
    let ver = int (ctrl.Read8 SdhciReg.HOST_VERSION)
    let caps = ctrl.Read32 SdhciReg.CAPABILITIES0
    let baseKhz = int ((caps >>> 8) &&& 0xFFu) * 1000
    let enc = uint16 (sdClockEncode ver baseKhz 400)
    ctrl.Write16(SdhciReg.CLOCK_CTRL, enc)
    let mutable polls = 0
    while (ctrl.Read16 SdhciReg.CLOCK_CTRL &&& SdhciClock.INT_STABLE) = 0us && polls < 100 do
        polls <- polls + 1
    ctrl.Write16(SdhciReg.CLOCK_CTRL, enc ||| SdhciClock.CARD_EN)
    polls

let private enumerateCard (ctrl: SdhciController) (expectHc: bool) =
    let r1 = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK
    let r1b = SdhciCmd.RESP_SHORT_BUSY ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK
    let r2 = SdhciCmd.RESP_LONG ||| SdhciCmd.CRC_CHECK
    let r3 = SdhciCmd.RESP_SHORT

    // CMD0
    sendCmd ctrl 0 0u SdhciCmd.RESP_NONE 0us
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    // CMD8
    sendCmd ctrl 8 0x1AAu r1 0us
    let r7 = ctrl.Read32 SdhciReg.RESPONSE0
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    // CMD55 + ACMD41 loop
    let mutable ocr = 0u
    let mutable loops = 0
    while (ocr &&& 0x80000000u) = 0u && loops < 10 do
        sendCmd ctrl 55 0u r1 0us
        ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
        sendCmd ctrl 41 (0x40300000u) r3 0us
        ocr <- ctrl.Read32 SdhciReg.RESPONSE0
        ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
        loops <- loops + 1
    // CMD2
    sendCmd ctrl 2 0u r2 0us
    let cid = (ctrl.Read32 SdhciReg.RESPONSE3, ctrl.Read32 SdhciReg.RESPONSE2, ctrl.Read32 SdhciReg.RESPONSE1, ctrl.Read32 SdhciReg.RESPONSE0)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    // CMD3
    sendCmd ctrl 3 0u r1 0us
    let r6 = ctrl.Read32 SdhciReg.RESPONSE0
    let rca = r6 &&& 0xFFFF0000u
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    // CMD9
    sendCmd ctrl 9 rca r2 0us
    let csd = (ctrl.Read32 SdhciReg.RESPONSE3, ctrl.Read32 SdhciReg.RESPONSE2, ctrl.Read32 SdhciReg.RESPONSE1, ctrl.Read32 SdhciReg.RESPONSE0)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    // CMD7
    sendCmd ctrl 7 rca r1b 0us
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END)
    if not expectHc then
        sendCmd ctrl 16 512u r1 0us
        ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    (r7, ocr, loops, rca, cid, csd)

let private setupReadyController (sizeBytes: int64) (cfgMod: SdCardConfig -> SdCardConfig) =
    let ram = RamDmaMemory(256 * 1024)
    let sink = RecordingIrqSink()
    let card = SdCard(cfgMod (SdCardConfig.defaultSdhc sizeBytes))
    let ctrl = SdhciController(SdhciConfig.defaultV3, ram, sink, card)
    enableHost ctrl true |> ignore
    let (_, _, _, rca, _, _) = enumerateCard ctrl true
    (ctrl, card, ram, sink, rca)

// ===================================================================== Tests

let private testPciConfigAndCaps () =
    section "PCI Config Space & Capabilities"
    let ram = RamDmaMemory(4096)
    let sink = RecordingIrqSink()
    let ctrl = SdhciController(SdhciConfig.defaultV3, ram, sink)

    checkEq "Vendor ID" 0x1B36us (ctrl.PciRead16 PciCfg.VENDOR_ID)
    checkEq "Device ID" 0x0007us (ctrl.PciRead16 PciCfg.DEVICE_ID)
    let revClass = ctrl.PciRead32 PciCfg.REV_CLASS
    checkEq "PCI class code 0x080501" PciCfg.SDHCI_CLASS_CODE (revClass >>> 8)
    checkEq "Header type 0" 0x00uy (ctrl.PciRead8 PciCfg.HEADER_TYPE)
    checkEq "Slot info = 1 slot on BAR0" 0x00uy (ctrl.PciRead8 PciCfg.SLOT_INFO)
    checkEq "INT_PIN = INTA#" 0x01uy (ctrl.PciRead8 PciCfg.INT_PIN)
    checkEq "CAP_PTR = 0x80" 0x80uy (ctrl.PciRead8 PciCfg.CAP_PTR)
    checkEq "PM cap ID" 0x01uy (ctrl.PciRead8 PciCfg.PM_CAP)
    checkEq "PM cap next = MSI (0x90)" 0x90uy (ctrl.PciRead8 (PciCfg.PM_CAP + 1))
    checkEq "MSI cap ID" 0x05uy (ctrl.PciRead8 PciCfg.MSI_CAP)
    checkEq "MSI 64-bit capable" 0x0080us (ctrl.PciRead16 (PciCfg.MSI_CAP + 2))

    // BAR0 sizing probe (4 KiB, 32-bit, non-prefetchable memory)
    ctrl.PciWrite32(PciCfg.BAR0, 0xFFFFFFFFu)
    checkEq "BAR0 size mask = 0xFFFFF000" 0xFFFFF000u (ctrl.PciRead32 PciCfg.BAR0)
    ctrl.PciWrite32(PciCfg.BAR0, 0xFEB01000u)
    checkEq "BAR0 assigned address" 0xFEB01000u (ctrl.PciRead32 PciCfg.BAR0)

    // SDHCI version & caps
    checkEq "Host Controller Version = SDHCI 3.00 (0x02)" 0x02uy (ctrl.Read8 SdhciReg.HOST_VERSION)
    let caps0 = ctrl.Read32 SdhciReg.CAPABILITIES0
    let caps1 = ctrl.Read32 SdhciReg.CAPABILITIES1
    check "CAPS0 advertises 3.3V" ((caps0 &&& SdhciCap0.VDD_330) <> 0u)
    check "CAPS0 advertises SDMA" ((caps0 &&& SdhciCap0.SDMA_SUPPORT) <> 0u)
    check "CAPS0 advertises ADMA2" ((caps0 &&& SdhciCap0.ADMA2_SUPPORT) <> 0u)
    check "CAPS0 advertises 64-bit sysbus" ((caps0 &&& SdhciCap0.SYSBUS_64BIT) <> 0u)
    check "CAPS0 base clock = 200 MHz" (((caps0 >>> 8) &&& 0xFFu) = 200u)
    check "CAPS0 slot type = removable (0)" (((caps0 >>> 30) &&& 3u) = 0u)
    check "CAPS1 advertises SDR50/SDR104/DDR50" ((caps1 &&& (SdhciCap1.SDR50 ||| SdhciCap1.SDR104 ||| SdhciCap1.DDR50)) = 7u)

    // No card present
    let stEmpty = ctrl.Read32 SdhciReg.PRESENT_STATE
    check "Empty slot: CARD_PRESENT=0" ((stEmpty &&& SdhciState.CARD_PRESENT) = 0u)

let private testClockHandshakeAndEnumeration () =
    section "Clock Handshake & Full SDHC/SDSC Enumeration"
    let ram = RamDmaMemory(8192)
    let cfg = { SdhciConfig.defaultV3 with ClockStablePolls = 3 }
    let card = SdCard({ SdCardConfig.defaultSdhc (2L * 1024L * 1024L) with InitBusyPolls = 2 })
    let ctrl = SdhciController(cfg, ram, SdhciIrqSink.none, card)

    // Check Present State matches drivers/storage/sdhci.fs `sdUnlocked`: 0xB0000
    let st = ctrl.Read32 SdhciReg.PRESENT_STATE
    check "Card present, stable, unlocked (0xB0000)" ((st &&& 0xB0000u) = 0xB0000u)

    let polls = enableHost ctrl true
    checkEq "Clock stable after 3 polls" 3 polls
    check "SD Clock Enable bit set" ((ctrl.Read16 SdhciReg.CLOCK_CTRL &&& SdhciClock.CARD_EN) <> 0us)

    let (r7, ocr, acmdLoops, rca, (cid3, cid2, cid1, cid0), (csd3, csd2, csd1, csd0)) = enumerateCard ctrl true
    checkEq "CMD8 echoes 0x1AA" 0x1AAu (r7 &&& 0xFFFu)
    checkEq "ACMD41 polled busy twice then ready" 3 acmdLoops
    check "OCR ready + CCS (SDHC)" ((ocr &&& 0xC0000000u) = 0xC0000000u)
    checkEq "RCA = 0x12340000" 0x12340000u rca
    let (mid, oid, psn) = sdParseCid cid3 cid2 cid1 cid0
    checkEq "CID MID" 0x03 mid
    checkEq "CID OID ('SD')" 0x5344 oid
    checkEq "CID PSN" 0x52425401u psn
    let blocks = sdParseCsd csd3 csd2 csd1 csd0 true
    checkEq "CSD v2.0 blocks = 4096 (2 MiB)" 4096L blocks
    check "CSD writable" (sdCsdWritable csd2 csd0)

    // Switch clock to 25 MHz as drivers/storage/sdhci.fs does
    let enc25 = uint16 (sdClockEncode 2 200000 25000)
    ctrl.Write16(SdhciReg.CLOCK_CTRL, 0us)
    ctrl.Write16(SdhciReg.CLOCK_CTRL, enc25)
    let mutable polls25 = 0
    while (ctrl.Read16 SdhciReg.CLOCK_CTRL &&& SdhciClock.INT_STABLE) = 0us && polls25 < 100 do
        polls25 <- polls25 + 1
    checkEq "25 MHz clock stabilizes after 3 polls" 3 polls25
    ctrl.Write16(SdhciReg.CLOCK_CTRL, enc25 ||| SdhciClock.CARD_EN)

    // CMD13 status check: TRAN (4 << 9 = 0x800) + READY_FOR_DATA (0x100) = 0x900
    sendCmd ctrl 13 rca (SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK) 0us
    checkEq "CMD13 returns TRAN + READY_FOR_DATA (0x900)" 0x0900u (ctrl.Read32 SdhciReg.RESPONSE0 &&& 0x1F00u)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)

    // SDSC card (byte-addressed, CSD v1.0)
    let sdscCard = SdCard(SdCardConfig.defaultSdsc (2L * 1024L * 1024L))
    let sdscCtrl = SdhciController(SdhciConfig.defaultV3, ram, SdhciIrqSink.none, sdscCard)
    enableHost sdscCtrl true |> ignore
    let (_, sdscOcr, _, sdscRca, _, (s3, s2, s1, s0)) = enumerateCard sdscCtrl false
    check "SDSC OCR ready with CCS=0" ((sdscOcr &&& 0xC0000000u) = 0x80000000u)
    checkEq "SDSC CSD v1.0 blocks = 4096" 4096L (sdParseCsd s3 s2 s1 s0 false)
    // Verify byte-addressed CMD17 at LBA 3 (byte offset 1536)
    let expected = makePattern 0x5Auy 512
    Array.Copy(expected, 0, sdscCard.Storage, 3 * 512, 512)
    sdscCtrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    sdscCtrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd sdscCtrl 17 (uint32 (3 * 512)) (SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK ||| SdhciCmd.DATA_PRESENT) SdhciTrns.READ
    let readBuf = Array.zeroCreate<byte> 512
    for i = 0 to 127 do
        wrLe32 readBuf (i * 4) (sdscCtrl.Read32 SdhciReg.BUFFER_DATA)
    check "SDSC byte-addressed CMD17 read matches" (readBuf = expected)
    ignore sdscRca

let private testPioSingleAndMultiBlock () =
    section "PIO Single-Block & Multi-Block Read/Write Persistence"
    let (ctrl, card, _, _, rca) = setupReadyController (2L * 1024L * 1024L) id
    let r1Data = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK ||| SdhciCmd.DATA_PRESENT
    let r1 = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK
    let r1b = SdhciCmd.RESP_SHORT_BUSY ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK

    // Single-block write (CMD24) matching drivers/storage/sdhci.fs exactly
    let pat1 = makePattern 0x11uy 512
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 24 10u r1Data 0us
    check "CMD24 latches RESPONSE & SPACE_AVAIL" ((ctrl.Read16 SdhciReg.INT_STATUS &&& (SdhciInt.RESPONSE ||| SdhciInt.SPACE_AVAIL)) = (SdhciInt.RESPONSE ||| SdhciInt.SPACE_AVAIL))
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.SPACE_AVAIL)
    check "Present State SPACE_AVAILABLE=1" ((ctrl.Read32 SdhciReg.PRESENT_STATE &&& SdhciState.SPACE_AVAILABLE) <> 0u)
    for i = 0 to 127 do
        ctrl.Write32(SdhciReg.BUFFER_DATA, rdLe32 pat1 (i * 4))
    check "CMD24 latches DATA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.DATA_END)

    // Fence with CMD13
    sendCmd ctrl 13 rca r1 0us
    checkEq "CMD13 after CMD24 = 0x900" 0x0900u (ctrl.Read32 SdhciReg.RESPONSE0 &&& 0x1F00u)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)

    // Single-block read (CMD17)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 17 10u r1Data SdhciTrns.READ
    check "CMD17 latches RESPONSE & DATA_AVAIL" ((ctrl.Read16 SdhciReg.INT_STATUS &&& (SdhciInt.RESPONSE ||| SdhciInt.DATA_AVAIL)) = (SdhciInt.RESPONSE ||| SdhciInt.DATA_AVAIL))
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_AVAIL)
    let rb1 = Array.zeroCreate<byte> 512
    for i = 0 to 127 do
        wrLe32 rb1 (i * 4) (ctrl.Read32 SdhciReg.BUFFER_DATA)
    check "CMD17 latches DATA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.DATA_END)
    check "PIO single-block readback matches written data" (rb1 = pat1)

    // Finite multi-block write (CMD25, 4 blocks, BLK_CNT_EN + AUTO_CMD12)
    let patMulti = makePattern 0x77uy (4 * 512)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 4us)
    sendCmd ctrl 25 20u r1Data (SdhciTrns.MULTI ||| SdhciTrns.BLK_CNT_EN ||| SdhciTrns.AUTO_CMD12)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    for b = 0 to 3 do
        check $"CMD25 block {b} SPACE_AVAIL ready" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.SPACE_AVAIL) <> 0us)
        ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.SPACE_AVAIL)
        for i = 0 to 127 do
            ctrl.Write32(SdhciReg.BUFFER_DATA, rdLe32 patMulti (b * 512 + i * 4))
    check "CMD25 latches DATA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    checkEq "CMD25 decremented BLOCK_COUNT to 0" 0us (ctrl.Read16 SdhciReg.BLOCK_COUNT)
    check "AUTO_CMD12 populated RESPONSE3" ((ctrl.Read32 SdhciReg.RESPONSE3 &&& 0x1F00u) = 0x0900u)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.DATA_END)

    // Open-ended multi-block read (CMD18, BLK_CNT_EN=0) stopped by explicit CMD12
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 0us)
    sendCmd ctrl 18 20u r1Data (SdhciTrns.MULTI ||| SdhciTrns.READ)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    let rbMulti = Array.zeroCreate<byte> (4 * 512)
    for b = 0 to 3 do
        check $"CMD18 block {b} DATA_AVAIL ready" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_AVAIL) <> 0us)
        ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.DATA_AVAIL)
        for i = 0 to 127 do
            wrLe32 rbMulti (b * 512 + i * 4) (ctrl.Read32 SdhciReg.BUFFER_DATA)
    // Stop open-ended CMD18 with CMD12 (Abort command type)
    sendCmd ctrl 12 0u (r1b ||| SdhciCmd.TYPE_ABORT) 0us
    check "CMD12 clears DAT_ACTIVE" ((ctrl.Read32 SdhciReg.PRESENT_STATE &&& SdhciState.DAT_ACTIVE) = 0u)
    check "CMD12 latches RESPONSE & DATA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& (SdhciInt.RESPONSE ||| SdhciInt.DATA_END)) = (SdhciInt.RESPONSE ||| SdhciInt.DATA_END))
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END)
    check "PIO multi-block readback matches" (rbMulti = patMulti)
    checkEq "Card returned to Tran state after CMD12" SdCardState.Tran card.State

let private testSdmaWithBoundarySplit () =
    section "SDMA Single/Multi-Block & 4 KiB Boundary Split"
    let (ctrl, card, ram, _, _) = setupReadyController (2L * 1024L * 1024L) id
    let r1Data = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK ||| SdhciCmd.DATA_PRESENT

    // Configure Host Control 1 for SDMA (bits 4:3 = 00)
    ctrl.Write8(SdhciReg.HOST_CTRL1, SdhciHostCtrl.DMA_SDMA)

    // Test SDMA write crossing a 4 KiB boundary: start at 0x1C00 (1024 bytes before 0x2000), write 4 blocks (2048 bytes).
    // First 2 blocks come from 0x1C00..0x1FFF, pause with DMA_END, driver redirects SDMA_ADDR to 0x4000 for blocks 2..3!
    let srcData = makePattern 0x33uy (4 * 512)
    Array.Copy(srcData, 0, ram.Bytes, 0x1C00, 1024)
    Array.Copy(srcData, 1024, ram.Bytes, 0x4000, 1024)

    ctrl.Write32(SdhciReg.SDMA_ADDR, 0x1C00u)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us) // bits 14:12 = 0 => 4 KiB SDMA boundary
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 4us)
    sendCmd ctrl 25 100u r1Data (SdhciTrns.DMA ||| SdhciTrns.MULTI ||| SdhciTrns.BLK_CNT_EN ||| SdhciTrns.AUTO_CMD12)

    check "SDMA write paused at 4 KiB boundary with DMA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DMA_END) <> 0us)
    check "SDMA write DATA_END not yet set" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) = 0us)
    checkEq "SDMA_ADDR advanced to 0x2000" 0x2000u (ctrl.Read32 SdhciReg.SDMA_ADDR)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DMA_END)

    // Redirect second half to non-contiguous page 0x4000
    ctrl.Write32(SdhciReg.SDMA_ADDR, 0x4000u)
    check "SDMA write resumed and finished with DATA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    checkEq "SDMA_ADDR advanced to 0x4400" 0x4400u (ctrl.Read32 SdhciReg.SDMA_ADDR)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.DATA_END)

    // Verify backing storage directly
    let stored = card.Storage.[100 * 512 .. 104 * 512 - 1]
    check "SDMA boundary-split write persisted to card storage" (stored = srcData)

    // SDMA read back across a 4 KiB boundary: 0x6C00..0x6FFF + 0x9000..0x93FF
    ctrl.Write32(SdhciReg.SDMA_ADDR, 0x6C00u)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 4us)
    sendCmd ctrl 18 100u r1Data (SdhciTrns.DMA ||| SdhciTrns.MULTI ||| SdhciTrns.BLK_CNT_EN ||| SdhciTrns.READ ||| SdhciTrns.AUTO_CMD12)
    check "SDMA read paused at 4 KiB boundary with DMA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DMA_END) <> 0us)
    checkEq "SDMA read SDMA_ADDR at 0x7000" 0x7000u (ctrl.Read32 SdhciReg.SDMA_ADDR)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DMA_END)
    ctrl.Write32(SdhciReg.SDMA_ADDR, 0x9000u)
    check "SDMA read completed with DATA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.DATA_END)

    let rdCombined = Array.zeroCreate<byte> 2048
    Array.Copy(ram.Bytes, 0x6C00, rdCombined, 0, 1024)
    Array.Copy(ram.Bytes, 0x9000, rdCombined, 1024, 1024)
    check "SDMA boundary-split readback matches written data" (rdCombined = srcData)

    // Bus Master disabled should refuse DMA
    ctrl.PciWrite16(PciCfg.COMMAND, PciCfg.CMD_MEM_SPACE)
    ctrl.Write32(SdhciReg.SDMA_ADDR, 0x1000u)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 17 100u r1Data (SdhciTrns.DMA ||| SdhciTrns.READ)
    check "DMA refused when PCI Bus Master disabled" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.DATA_TIMEOUT) <> 0us)
    ctrl.Write32(SdhciReg.INT_STATUS, 0xFFFFFFFFu)
    ctrl.PciWrite16(PciCfg.COMMAND, PciCfg.CMD_MEM_SPACE ||| PciCfg.CMD_BUS_MASTER)

let private testAdma2_32BitScatterGather () =
    section "ADMA2 32-bit Scatter-Gather (NOP / LINK / TRAN / INT / END)"
    let (ctrl, card, ram, _, _) = setupReadyController (2L * 1024L * 1024L) id
    let r1Data = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK ||| SdhciCmd.DATA_PRESENT

    ctrl.Write8(SdhciReg.HOST_CTRL1, SdhciHostCtrl.DMA_ADMA32)

    // Write 4 blocks (2048 bytes) scattered across 3 non-contiguous pages: 512B + 1024B + 512B
    let data = makePattern 0x99uy 2048
    Array.Copy(data, 0,    ram.Bytes, 0x10000, 512)
    Array.Copy(data, 512,  ram.Bytes, 0x14000, 1024)
    Array.Copy(data, 1536, ram.Bytes, 0x18000, 512)

    // Table 1 at 0x0100: [NOP, TRAN 512B@0x10000, LINK -> 0x0200]
    let t1 = 0x0100
    writeAdma32Desc ram.Bytes (t1 + 0)  (Adma2Attr.VALID ||| Adma2Attr.ACT_NOP) 0us 0u
    writeAdma32Desc ram.Bytes (t1 + 8)  (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN) 512us 0x10000u
    writeAdma32Desc ram.Bytes (t1 + 16) (Adma2Attr.VALID ||| Adma2Attr.ACT_LINK) 0us 0x0200u

    // Table 2 at 0x0200: [TRAN 1024B@0x14000 (INT), NOP, TRAN 512B@0x18000 (END)]
    let t2 = 0x0200
    writeAdma32Desc ram.Bytes (t2 + 0)  (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.INT) 1024us 0x14000u
    writeAdma32Desc ram.Bytes (t2 + 8)  (Adma2Attr.VALID ||| Adma2Attr.ACT_NOP) 0us 0u
    writeAdma32Desc ram.Bytes (t2 + 16) (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 512us 0x18000u

    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, uint32 t1)
    ctrl.Write32(SdhciReg.ADMA_ADDR_HI, 0u)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 4us)
    sendCmd ctrl 25 200u r1Data (SdhciTrns.DMA ||| SdhciTrns.MULTI ||| SdhciTrns.BLK_CNT_EN ||| SdhciTrns.AUTO_CMD12)

    let st = ctrl.Read16 SdhciReg.INT_STATUS
    check "ADMA2 32-bit write sets DATA_END" ((st &&& SdhciInt.DATA_END) <> 0us)
    check "ADMA2 32-bit write sets DMA_END (INT flag)" ((st &&& SdhciInt.DMA_END) <> 0us)
    checkEq "ADMA2 32-bit write has no errors" 0us (ctrl.Read16 SdhciReg.ERR_INT_STATUS)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END ||| SdhciInt.DMA_END)
    check "ADMA2 32-bit write persisted to card" (card.Storage.[200 * 512 .. 204 * 512 - 1] = data)

    // Now read back into 3 different non-contiguous buffers using a 32-bit ADMA2 chain
    writeAdma32Desc ram.Bytes (t1 + 0)  (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN) 768us 0x20000u
    writeAdma32Desc ram.Bytes (t1 + 8)  (Adma2Attr.VALID ||| Adma2Attr.ACT_LINK) 0us 0x0200u
    writeAdma32Desc ram.Bytes (t2 + 0)  (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN) 768us 0x24000u
    writeAdma32Desc ram.Bytes (t2 + 8)  (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 512us 0x28000u

    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, uint32 t1)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 4us)
    sendCmd ctrl 18 200u r1Data (SdhciTrns.DMA ||| SdhciTrns.MULTI ||| SdhciTrns.BLK_CNT_EN ||| SdhciTrns.READ ||| SdhciTrns.AUTO_CMD12)
    check "ADMA2 32-bit read sets DATA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END)

    let out = Array.zeroCreate<byte> 2048
    Array.Copy(ram.Bytes, 0x20000, out, 0,    768)
    Array.Copy(ram.Bytes, 0x24000, out, 768,  768)
    Array.Copy(ram.Bytes, 0x28000, out, 1536, 512)
    check "ADMA2 32-bit scatter-gather readback matches" (out = data)

let private testAdma2_64BitHighAddresses () =
    section "ADMA2 64-bit Scatter-Gather (>4 GiB Physical Addresses)"
    let descBase1 = 0x00000001_00000000UL // > 4 GiB!
    let descBase2 = 0x00000002_00001000UL
    let dataBaseA = 0x00000003_80000000UL
    let dataBaseB = 0x00000004_C0002000UL
    let outBaseA  = 0x00000005_00000000UL
    let outBaseB  = 0x00000006_00004000UL

    let d1 = Array.zeroCreate<byte> 128
    let d2 = Array.zeroCreate<byte> 128
    let bA = makePattern 0xA5uy 1024
    let bB = makePattern 0xC3uy 1024
    let oA = Array.zeroCreate<byte> 1024
    let oB = Array.zeroCreate<byte> 1024

    let mem = RegionDmaMemory([
        (descBase1, d1)
        (descBase2, d2)
        (dataBaseA, bA)
        (dataBaseB, bB)
        (outBaseA, oA)
        (outBaseB, oB)
    ])
    let card = SdCard(SdCardConfig.defaultSdhc (2L * 1024L * 1024L))
    let ctrl = SdhciController(SdhciConfig.defaultV3, mem, SdhciIrqSink.none, card)
    enableHost ctrl true |> ignore
    enumerateCard ctrl true |> ignore
    let r1Data = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK ||| SdhciCmd.DATA_PRESENT

    ctrl.Write8(SdhciReg.HOST_CTRL1, SdhciHostCtrl.DMA_ADMA64)

    // 12-byte 64-bit descriptors: [NOP, TRAN 1024B@dataBaseA, LINK -> descBase2] -> [TRAN 1024B@dataBaseB (END)]
    writeAdma64Desc d1 0  (Adma2Attr.VALID ||| Adma2Attr.ACT_NOP) 0us 0UL
    writeAdma64Desc d1 12 (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN) 1024us dataBaseA
    writeAdma64Desc d1 24 (Adma2Attr.VALID ||| Adma2Attr.ACT_LINK) 0us descBase2
    writeAdma64Desc d2 0  (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 1024us dataBaseB

    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, uint32 (descBase1 &&& 0xFFFFFFFFUL))
    ctrl.Write32(SdhciReg.ADMA_ADDR_HI, uint32 (descBase1 >>> 32))
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 4us)
    sendCmd ctrl 25 300u r1Data (SdhciTrns.DMA ||| SdhciTrns.MULTI ||| SdhciTrns.BLK_CNT_EN ||| SdhciTrns.AUTO_CMD12)
    check "ADMA2 64-bit write completed with DATA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    checkEq "ADMA2 64-bit write no error" 0us (ctrl.Read16 SdhciReg.ERR_INT_STATUS)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END)

    // Read back to >4 GiB output buffers
    writeAdma64Desc d1 0  (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN) 1024us outBaseA
    writeAdma64Desc d1 12 (Adma2Attr.VALID ||| Adma2Attr.ACT_LINK) 0us descBase2
    writeAdma64Desc d2 0  (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 1024us outBaseB

    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, uint32 (descBase1 &&& 0xFFFFFFFFUL))
    ctrl.Write32(SdhciReg.ADMA_ADDR_HI, uint32 (descBase1 >>> 32))
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 4us)
    sendCmd ctrl 18 300u r1Data (SdhciTrns.DMA ||| SdhciTrns.MULTI ||| SdhciTrns.BLK_CNT_EN ||| SdhciTrns.READ ||| SdhciTrns.AUTO_CMD12)
    check "ADMA2 64-bit read completed with DATA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END)
    check "ADMA2 64-bit segment A matches" (oA = bA)
    check "ADMA2 64-bit segment B matches" (oB = bB)

let private testAdma2ErrorReporting () =
    section "ADMA2 Error Reporting (Invalid Desc, Len Mismatch, Unmapped, Loop)"
    let (ctrl, _, ram, _, _) = setupReadyController (2L * 1024L * 1024L) id
    let r1Data = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK ||| SdhciCmd.DATA_PRESENT
    ctrl.Write8(SdhciReg.HOST_CTRL1, SdhciHostCtrl.DMA_ADMA32)

    // 1. Invalid descriptor (Valid=0)
    writeAdma32Desc ram.Bytes 0x0400 (Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 512us 0x10000u
    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, 0x0400u)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 17 0u r1Data (SdhciTrns.DMA ||| SdhciTrns.READ)
    check "Invalid desc raises ERR_ADMA" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.ADMA) <> 0us)
    checkEq "Invalid desc ADMA_ERR_STATUS = ST_FDS (0x01)" SdhciAdmaErr.ST_FDS (ctrl.Read8 SdhciReg.ADMA_ERR_STATUS)
    ctrl.Write32(SdhciReg.INT_STATUS, 0xFFFFFFFFu)

    // 2. Length mismatch (descriptor has 1024B, block count expects 512B)
    writeAdma32Desc ram.Bytes 0x0400 (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 1024us 0x10000u
    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, 0x0400u)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 17 0u r1Data (SdhciTrns.DMA ||| SdhciTrns.READ)
    check "Length mismatch raises ERR_ADMA" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.ADMA) <> 0us)
    checkEq "Length mismatch sets LEN_MISMATCH|ST_TFR (0x07)" (SdhciAdmaErr.LEN_MISMATCH ||| SdhciAdmaErr.ST_TFR) (ctrl.Read8 SdhciReg.ADMA_ERR_STATUS)
    ctrl.Write32(SdhciReg.INT_STATUS, 0xFFFFFFFFu)

    // 3. Unmapped DMA target address (past RAM size 256 KiB)
    writeAdma32Desc ram.Bytes 0x0400 (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 512us 0x00F00000u
    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, 0x0400u)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 17 0u r1Data (SdhciTrns.DMA ||| SdhciTrns.READ)
    check "Unmapped target raises ERR_ADMA" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.ADMA) <> 0us)
    checkEq "Unmapped target sets ST_TFR (0x03)" SdhciAdmaErr.ST_TFR (ctrl.Read8 SdhciReg.ADMA_ERR_STATUS)
    ctrl.Write32(SdhciReg.INT_STATUS, 0xFFFFFFFFu)

    // 4. Infinite LINK self-loop detection
    writeAdma32Desc ram.Bytes 0x0400 (Adma2Attr.VALID ||| Adma2Attr.ACT_LINK) 0us 0x0400u
    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, 0x0400u)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 17 0u r1Data (SdhciTrns.DMA ||| SdhciTrns.READ)
    check "LINK loop caught with ERR_ADMA" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.ADMA) <> 0us)
    checkEq "LINK loop sets ST_FDS (0x01)" SdhciAdmaErr.ST_FDS (ctrl.Read8 SdhciReg.ADMA_ERR_STATUS)
    ctrl.Write32(SdhciReg.INT_STATUS, 0xFFFFFFFFu)

let private testIrqMaskingW1cIntxAndMsi () =
    section "IRQ Masking, W1C Summary Bit, INTx & MSI"
    let (ctrl, _, _, sink, _) = setupReadyController (2L * 1024L * 1024L) id
    let r1 = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK

    // Status enabled, signal disabled -> status latches, INTx stays low
    ctrl.Write16(SdhciReg.INT_SIGNAL_EN, 0us)
    sendCmd ctrl 13 0x12340000u r1 0us
    check "Status latches with SIG_EN=0" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.RESPONSE) <> 0us)
    check "INTx stays low with SIG_EN=0" (not sink.IntxLevel)
    checkEq "SLOT_INT_STATUS=0 with SIG_EN=0" 0us (ctrl.Read16 SdhciReg.SLOT_INT_STATUS)

    // Enable signal -> INTx rises & SLOT_INT_STATUS=1 & PCI Status bit 3=1
    ctrl.Write16(SdhciReg.INT_SIGNAL_EN, SdhciInt.RESPONSE)
    check "INTx asserts when SIG_EN set" sink.IntxLevel
    checkEq "SLOT_INT_STATUS bit 0 = 1" 1us (ctrl.Read16 SdhciReg.SLOT_INT_STATUS)
    check "PCI Status INT bit set" ((ctrl.PciRead16 PciCfg.STATUS &&& PciCfg.STATUS_INT) <> 0us)

    // PCI INTx Disable masks pin without clearing status
    ctrl.PciWrite16(PciCfg.COMMAND, PciCfg.CMD_MEM_SPACE ||| PciCfg.CMD_BUS_MASTER ||| PciCfg.CMD_INTX_DISABLE)
    check "INTx deasserts with PCI INTX_DISABLE" (not sink.IntxLevel)
    ctrl.PciWrite16(PciCfg.COMMAND, PciCfg.CMD_MEM_SPACE ||| PciCfg.CMD_BUS_MASTER)
    check "INTx reasserts when INTX_DISABLE cleared" sink.IntxLevel

    // W1C clears INTx
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    check "W1C deasserts INTx" (not sink.IntxLevel)

    // Error summary bit 15 is RO; cannot be cleared directly via 0x30
    ctrl.Write16(SdhciReg.ERR_SIGNAL_EN, SdhciErr.CMD_CRC)
    ctrl.InjectFault CmdCrcError
    sendCmd ctrl 13 0x12340000u r1 0us
    check "Error sets INT_STATUS bit 15 (ERROR)" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.ERROR) <> 0us)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.ERROR) // Attempt to W1C bit 15 directly
    check "INT_STATUS bit 15 survives direct W1C" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.ERROR) <> 0us)
    ctrl.Write16(SdhciReg.ERR_INT_STATUS, SdhciErr.CMD_CRC) // Clear underlying error bit
    check "Clearing ERR_INT_STATUS clears summary bit 15" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.ERROR) = 0us)

    // Enable 64-bit MSI -> fires MSI callback instead of INTx
    sink.Clear()
    ctrl.PciWrite32(PciCfg.MSI_CAP + 4, 0xFEE00000u)
    ctrl.PciWrite32(PciCfg.MSI_CAP + 8, 0x00000000u)
    ctrl.PciWrite16(PciCfg.MSI_CAP + 12, 0x41us)
    ctrl.PciWrite16(PciCfg.MSI_CAP + 2, 0x0001us)
    check "MSI enabled in config space" ctrl.IsMsiEnabled
    sendCmd ctrl 13 0x12340000u r1 0us
    check "INTx remains low when MSI enabled" (not sink.IntxLevel)
    checkEq "MSI fired once" 1 sink.MsiEvents.Count
    checkEq "MSI addr/data exact" (0xFEE00000UL, 0x41u) sink.MsiEvents.[0]
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)

let private testHotUnplugMidTransferAndReinsert () =
    section "Hot-Unplug Mid-Transfer & Re-Insert Recovery"
    let (ctrl, _, _, _, _) = setupReadyController (2L * 1024L * 1024L) id
    let r1Data = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK ||| SdhciCmd.DATA_PRESENT

    // Start 4-block PIO read
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 4us)
    sendCmd ctrl 18 0u r1Data (SdhciTrns.MULTI ||| SdhciTrns.BLK_CNT_EN ||| SdhciTrns.READ)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_AVAIL)
    // Drain only block 0
    for _ = 0 to 127 do
        ctrl.Read32 SdhciReg.BUFFER_DATA |> ignore
    check "Mid-transfer DAT_ACTIVE=1 before unplug" ((ctrl.Read32 SdhciReg.PRESENT_STATE &&& SdhciState.DAT_ACTIVE) <> 0u)

    // Hot-unplug card mid-transfer!
    ctrl.RemoveCard()
    let stAfter = ctrl.Read32 SdhciReg.PRESENT_STATE
    check "Hot-unplug clears CARD_PRESENT" ((stAfter &&& SdhciState.CARD_PRESENT) = 0u)
    check "Hot-unplug aborts DAT_ACTIVE & DATA_AVAILABLE" ((stAfter &&& (SdhciState.DAT_ACTIVE ||| SdhciState.DATA_AVAILABLE)) = 0u)
    check "Hot-unplug latches CARD_REMOVE (0x80)" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.CARD_REMOVE) <> 0us)

    // Verify drivers/storage/sdhci.fs line-reset invariant: CARD_REMOVE survives SW_RST_CMD | SW_RST_DAT!
    ctrl.Write8(SdhciReg.SW_RESET, SdhciReset.CMD ||| SdhciReset.DATA)
    check "SW_RST_CMD|DAT self-cleared" (((ctrl.Read32 SdhciReg.CLOCK_CTRL) &&& 0x06000000u) = 0u)
    ctrl.Write32(SdhciReg.INT_STATUS, 0x007F0033u)
    check "CARD_REMOVE survives line reset + 0x007F0033 W1C" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.CARD_REMOVE) <> 0us)

    // Command while empty fails with CMD_TIMEOUT
    sendCmd ctrl 13 0x12340000u (SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK) 0us
    check "Command on empty slot raises CMD_TIMEOUT" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.CMD_TIMEOUT) <> 0us)
    ctrl.Write16(SdhciReg.ERR_INT_STATUS, SdhciErr.CMD_TIMEOUT)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.CARD_REMOVE)

    // Re-insert new card and verify full re-enumeration works
    let replacement = SdCard({ SdCardConfig.defaultSdhc (2L * 1024L * 1024L) with SerialNumber = 0xCAFEBABEu })
    ctrl.InsertCard replacement
    check "Re-insert latches CARD_INSERT (0x40)" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.CARD_INSERT) <> 0us)
    check "Re-insert sets CARD_PRESENT|CARD_STABLE" ((ctrl.Read32 SdhciReg.PRESENT_STATE &&& 0x30000u) = 0x30000u)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.CARD_INSERT)
    let (_, _, _, _, (cid3, cid2, cid1, cid0), _) = enumerateCard ctrl true
    let (_, _, psn) = sdParseCid cid3 cid2 cid1 cid0
    checkEq "Replacement card enumerated with new PSN" 0xCAFEBABEu psn

let private testWriteProtectAndFaultInjection () =
    section "Write-Protect & Fault Injection (CMD / DATA / ADMA)"
    // Write-protected card
    let (wpCtrl, wpCard, _, _, _) =
        setupReadyController (2L * 1024L * 1024L) (fun c -> { c with WriteProtected = true })
    check "WP card has Present State bit 19 = 0" ((wpCtrl.Read32 SdhciReg.PRESENT_STATE &&& SdhciState.WRITE_PROTECT) = 0u)
    let wpPat = makePattern 0xEEuy 512
    Array.fill wpCard.Storage 0 512 0xAAuy
    wpCtrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    wpCtrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd wpCtrl 24 0u (SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK ||| SdhciCmd.DATA_PRESENT) 0us
    check "WP card rejects CMD24 with WP_VIOLATION" ((wpCtrl.Read32 SdhciReg.RESPONSE0 &&& SdStatus.WP_VIOLATION) <> 0u)
    check "WP card storage unmodified" (wpCard.Storage.[0] = 0xAAuy)
    ignore wpPat

    // Fault injection on healthy controller
    let (ctrl, card, ram, _, rca) = setupReadyController (2L * 1024L * 1024L) id
    let r1 = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK
    let r1Data = r1 ||| SdhciCmd.DATA_PRESENT

    ctrl.InjectFault CmdTimeout
    sendCmd ctrl 13 rca r1 0us
    check "Injected CmdTimeout sets ERR_CMD_TIMEOUT" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.CMD_TIMEOUT) <> 0us)
    ctrl.Write32(SdhciReg.INT_STATUS, 0xFFFFFFFFu)

    ctrl.InjectFault CmdCrcError
    sendCmd ctrl 13 rca r1 0us
    check "Injected CmdCrcError sets ERR_CMD_CRC" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.CMD_CRC) <> 0us)
    ctrl.Write32(SdhciReg.INT_STATUS, 0xFFFFFFFFu)

    ctrl.InjectFault CmdEndBitError
    sendCmd ctrl 13 rca r1 0us
    check "Injected CmdEndBitError sets ERR_CMD_END_BIT" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.CMD_END_BIT) <> 0us)
    ctrl.Write32(SdhciReg.INT_STATUS, 0xFFFFFFFFu)

    ctrl.InjectFault CmdIndexError
    sendCmd ctrl 13 rca r1 0us
    check "Injected CmdIndexError sets ERR_CMD_INDEX" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.CMD_INDEX) <> 0us)
    ctrl.Write32(SdhciReg.INT_STATUS, 0xFFFFFFFFu)

    // Data CRC error on PIO read (command succeeds, data phase fails)
    ctrl.InjectFault DataCrcError
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 17 0u r1Data SdhciTrns.READ
    check "DataCrcError: CMD succeeds with RESPONSE" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.RESPONSE) <> 0us)
    check "DataCrcError: sets ERR_DATA_CRC" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.DATA_CRC) <> 0us)
    check "DataCrcError: aborts transfer" ((ctrl.Read32 SdhciReg.PRESENT_STATE &&& SdhciState.DAT_ACTIVE) = 0u)
    ctrl.Write32(SdhciReg.INT_STATUS, 0xFFFFFFFFu)

    // Data CRC error on PIO write prevents committing to storage
    Array.fill card.Storage (5 * 512) 512 0x42uy
    ctrl.InjectFault DataCrcError
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 24 5u r1Data 0us
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.SPACE_AVAIL)
    for _ = 0 to 127 do
        ctrl.Write32(SdhciReg.BUFFER_DATA, 0xDEADBEEFu)
    check "PIO write DataCrcError sets ERR_DATA_CRC" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.DATA_CRC) <> 0us)
    check "PIO write DataCrcError leaves storage untouched" (card.Storage.[5 * 512] = 0x42uy)
    ctrl.Write32(SdhciReg.INT_STATUS, 0xFFFFFFFFu)

    // ADMA injected error
    ctrl.Write8(SdhciReg.HOST_CTRL1, SdhciHostCtrl.DMA_ADMA32)
    writeAdma32Desc ram.Bytes 0x0500 (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 512us 0x10000u
    ctrl.InjectFault (AdmaError (SdhciAdmaErr.LEN_MISMATCH ||| SdhciAdmaErr.ST_FDS))
    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, 0x0500u)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 17 0u r1Data (SdhciTrns.DMA ||| SdhciTrns.READ)
    check "Injected AdmaError sets ERR_ADMA" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.ADMA) <> 0us)
    checkEq "Injected AdmaError status preserved" (SdhciAdmaErr.LEN_MISMATCH ||| SdhciAdmaErr.ST_FDS) (ctrl.Read8 SdhciReg.ADMA_ERR_STATUS)
    ctrl.Write32(SdhciReg.INT_STATUS, 0xFFFFFFFFu)

let private testSwResetRecovery () =
    section "Software Reset Recovery"
    let (ctrl, card, _, _, _) = setupReadyController (2L * 1024L * 1024L) id
    let r1Data = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK ||| SdhciCmd.DATA_PRESENT

    // Write a known block before reset
    let before = makePattern 0xF0uy 512
    Array.Copy(before, 0, card.Storage, 7 * 512, 512)

    // Dirty controller state: start transfer, inject error, set clock/power/enable
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 4us)
    sendCmd ctrl 18 0u r1Data (SdhciTrns.MULTI ||| SdhciTrns.BLK_CNT_EN ||| SdhciTrns.READ)
    ctrl.InjectFault DataTimeout
    ctrl.Write8(SdhciReg.SW_RESET, SdhciReset.ALL)

    checkEq "SW_RST_ALL self-clears" 0uy (ctrl.Read8 SdhciReg.SW_RESET)
    checkEq "SW_RST_ALL clears INT_STATUS" 0us (ctrl.Read16 SdhciReg.INT_STATUS)
    checkEq "SW_RST_ALL clears INT_ENABLE" 0us (ctrl.Read16 SdhciReg.INT_ENABLE)
    checkEq "SW_RST_ALL clears CLOCK_CTRL" 0us (ctrl.Read16 SdhciReg.CLOCK_CTRL)
    checkEq "SW_RST_ALL clears POWER_CTRL" 0uy (ctrl.Read8 SdhciReg.POWER_CTRL)
    checkEq "SW_RST_ALL clears BLOCK_SIZE" 0us (ctrl.Read16 SdhciReg.BLOCK_SIZE)
    check "SW_RST_ALL retains HOST_VERSION = 0x02" (ctrl.Read8 SdhciReg.HOST_VERSION = 0x02uy)
    check "SW_RST_ALL retains CARD_PRESENT" ((ctrl.Read32 SdhciReg.PRESENT_STATE &&& SdhciState.CARD_PRESENT) <> 0u)

    // Clear queued fault, re-init, re-enumerate, verify LBA 7 survived!
    ctrl.ClearFaults()
    enableHost ctrl true |> ignore
    enumerateCard ctrl true |> ignore

    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 17 7u r1Data SdhciTrns.READ
    let after = Array.zeroCreate<byte> 512
    for i = 0 to 127 do
        wrLe32 after (i * 4) (ctrl.Read32 SdhciReg.BUFFER_DATA)
    check "Post-reset re-init readback matches pre-reset block" (after = before)

let private enumerateMmcCard (ctrl: SdhciController) (rca: uint32) =
    let r1 = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK
    let r1b = SdhciCmd.RESP_SHORT_BUSY ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK
    let r2 = SdhciCmd.RESP_LONG ||| SdhciCmd.CRC_CHECK
    let r3 = SdhciCmd.RESP_SHORT
    let r1Data = r1 ||| SdhciCmd.DATA_PRESENT

    // CMD0
    sendCmd ctrl 0 0u SdhciCmd.RESP_NONE 0us
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    // CMD1 poll loop
    let mutable ocr = 0u
    let mutable loops = 0
    while (ocr &&& 0x80000000u) = 0u && loops < 10 do
        sendCmd ctrl 1 0x40300000u r3 0us
        ocr <- ctrl.Read32 SdhciReg.RESPONSE0
        ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
        loops <- loops + 1
    // CMD2
    sendCmd ctrl 2 0u r2 0us
    let cid = (ctrl.Read32 SdhciReg.RESPONSE3, ctrl.Read32 SdhciReg.RESPONSE2, ctrl.Read32 SdhciReg.RESPONSE1, ctrl.Read32 SdhciReg.RESPONSE0)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    // CMD3 (host assigns RCA in eMMC mode)
    sendCmd ctrl 3 rca r1 0us
    let cmd3Resp = ctrl.Read32 SdhciReg.RESPONSE0
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    // CMD9
    sendCmd ctrl 9 rca r2 0us
    let csd = (ctrl.Read32 SdhciReg.RESPONSE3, ctrl.Read32 SdhciReg.RESPONSE2, ctrl.Read32 SdhciReg.RESPONSE1, ctrl.Read32 SdhciReg.RESPONSE0)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    // CMD7
    sendCmd ctrl 7 rca r1b 0us
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END)
    // CMD8 SEND_EXT_CSD (512-byte PIO read)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 8 0u r1Data SdhciTrns.READ
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_AVAIL)
    let ext = Array.zeroCreate<byte> 512
    for i = 0 to 127 do
        wrLe32 ext (i * 4) (ctrl.Read32 SdhciReg.BUFFER_DATA)
    let tc = (ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.DATA_END)
    (ocr, loops, cmd3Resp, cid, csd, ext, tc)

let private sdParseCidMmc (r3: uint32) (r2: uint32) (r1: uint32) (r0: uint32) =
    ignore r2
    let mid = int ((r3 >>> 16) &&& 0xFFu)
    let oid = int (r3 &&& 0xFFu)
    let psn = ((r1 &&& 0xFFu) <<< 24) ||| ((r0 >>> 8) &&& 0xFFFFFFu)
    (mid, oid, psn)

let private testEmmcEnumerationAndData () =
    section "eMMC Enumeration (CMD1/2/3/7/8 EXT_CSD/9) & Data Transfers"
    let ram = RamDmaMemory(256 * 1024)
    let sink = RecordingIrqSink()
    let logicalSectors = 8388608u // 4 GiB logical SEC_COUNT (> 4194304L required by drivers/storage/sdhci.fs)
    let cardCfg =
        { SdCardConfig.defaultMmc (2L * 1024L * 1024L) with
            InitBusyPolls = 2
            ManufacturerId = 0x15uy
            OemId = 0x0045us
            SerialNumber = 0xA1B2C3D4u
            ExtCsdSectorCount = Some logicalSectors }
    let card = SdCard(cardCfg)
    let ctrl = SdhciController(SdhciConfig.defaultEmmcV3, ram, sink, card)

    checkEq "eMMC CAPS0 slot type = embedded (1)" 1u ((ctrl.Read32 SdhciReg.CAPABILITIES0 >>> 30) &&& 3u)
    enableHost ctrl true |> ignore

    // Negative check in Idle: eMMC ignores SD CMD8 SEND_IF_COND and SD CMD55
    let r1 = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK
    let r1Data = r1 ||| SdhciCmd.DATA_PRESENT
    sendCmd ctrl 0 0u SdhciCmd.RESP_NONE 0us
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    sendCmd ctrl 8 0x1AAu r1 0us
    checkEq "eMMC CMD8 in Idle yields plain CMD_TIMEOUT (0x00010000)" 0x00010000u (ctrl.Read32 SdhciReg.INT_STATUS &&& 0xFFFF0080u)
    ctrl.Write8(SdhciReg.SW_RESET, SdhciReset.CMD ||| SdhciReset.DATA)
    ctrl.Write32(SdhciReg.INT_STATUS, 0x007F0033u)
    checkEq "Line reset clears CMD_TIMEOUT cleanly" 0us (ctrl.Read16 SdhciReg.ERR_INT_STATUS)

    sendCmd ctrl 55 0u r1 0us
    check "eMMC CMD55 in Idle times out" ((ctrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.CMD_TIMEOUT) <> 0us)
    ctrl.Write32(SdhciReg.INT_STATUS, 0xFFFFFFFFu)

    // Full eMMC enumeration matching drivers/storage/sdhci.fs mmcIdentify
    let rca = 0x00010000u
    let (ocr, loops, cmd3Resp, (cid3, cid2, cid1, cid0), (csd3, csd2, csd1, csd0), ext, extTc) = enumerateMmcCard ctrl rca
    checkEq "eMMC CMD1 polled busy twice then ready" 3 loops
    checkEq "eMMC OCR ready + sector mode (0xC0000000)" 0xC0000000u (ocr &&& 0xE0000000u)
    checkEq "eMMC CMD3 R1 has no error bits" 0u (cmd3Resp &&& 0xFFFFE008u)
    checkEq "eMMC card RCA assigned by host" 0x0001us card.Rca
    let (mid, oid, psn) = sdParseCidMmc cid3 cid2 cid1 cid0
    checkEq "eMMC CID MID" 0x15 mid
    checkEq "eMMC CID OID" 0x45 oid
    checkEq "eMMC CID PSN" 0xA1B2C3D4u psn
    checkEq "eMMC CSD SPEC_VERS = 4" 4u ((csd3 >>> 18) &&& 15u)
    check "eMMC CSD writable" (sdCsdWritable csd2 csd0)
    check "eMMC CMD8 EXT_CSD completed with DATA_END" extTc
    check "eMMC CMD8 EXT_CSD matches card.ExtCsd byte-for-byte" (ext = card.ExtCsd)
    check "eMMC EXT_CSD_REV (byte 192) >= 2" (ext.[192] >= 2uy)
    checkEq "eMMC PARTITION_CONFIG user area (byte 179 & 7 = 0)" 0uy (ext.[179] &&& 7uy)
    checkEq "eMMC DATA_SECTOR_SIZE = 512B (byte 61 = 0)" 0uy ext.[61]
    checkEq "eMMC SEC_COUNT (bytes 212..215 LE)" logicalSectors (rdLe32 ext 212)
    checkEq "eMMC returned to Tran after CMD8" SdCardState.Tran card.State

    // CMD8 EXT_CSD via SDMA and ADMA2 32-bit
    ctrl.Write8(SdhciReg.HOST_CTRL1, SdhciHostCtrl.DMA_SDMA)
    ctrl.Write32(SdhciReg.SDMA_ADDR, 0x2000u)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 8 0u r1Data (SdhciTrns.DMA ||| SdhciTrns.READ)
    check "eMMC CMD8 EXT_CSD SDMA completes" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END)
    check "eMMC CMD8 EXT_CSD SDMA matches byte-for-byte" (ram.Bytes.[0x2000 .. 0x21FF] = card.ExtCsd)

    ctrl.Write8(SdhciReg.HOST_CTRL1, SdhciHostCtrl.DMA_ADMA32)
    writeAdma32Desc ram.Bytes 0x0600 (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 512us 0x3000u
    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, 0x0600u)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 8 0u r1Data (SdhciTrns.DMA ||| SdhciTrns.READ)
    check "eMMC CMD8 EXT_CSD ADMA2 completes" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END)
    check "eMMC CMD8 EXT_CSD ADMA2 matches byte-for-byte" (ram.Bytes.[0x3000 .. 0x31FF] = card.ExtCsd)

    // CMD16 rejects non-512 block length on sector-addressed eMMC
    sendCmd ctrl 16 256u r1 0us
    check "eMMC CMD16 rejects non-512 block length" ((ctrl.Read32 SdhciReg.RESPONSE0 &&& SdStatus.BLOCK_LEN_ERROR) <> 0u)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)

    // Sector-addressed PIO single-block write (CMD24) & read (CMD17)
    let pat1 = makePattern 0x61uy 512
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 24 12u r1Data 0us
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.SPACE_AVAIL)
    for i = 0 to 127 do
        ctrl.Write32(SdhciReg.BUFFER_DATA, rdLe32 pat1 (i * 4))
    check "eMMC CMD24 sets DATA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.DATA_END)
    sendCmd ctrl 13 rca r1 0us
    checkEq "eMMC CMD13 after CMD24 = 0x900" 0x0900u (ctrl.Read32 SdhciReg.RESPONSE0 &&& 0x1F00u)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)

    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 17 12u r1Data SdhciTrns.READ
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_AVAIL)
    let rb1 = Array.zeroCreate<byte> 512
    for i = 0 to 127 do
        wrLe32 rb1 (i * 4) (ctrl.Read32 SdhciReg.BUFFER_DATA)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.DATA_END)
    check "eMMC PIO CMD24/CMD17 round-trip matches" (rb1 = pat1)

    // Multi-block CMD25 write & CMD18 read with AUTO_CMD12
    let patM = makePattern 0x82uy (4 * 512)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 4us)
    sendCmd ctrl 25 32u r1Data (SdhciTrns.MULTI ||| SdhciTrns.BLK_CNT_EN ||| SdhciTrns.AUTO_CMD12)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    for b = 0 to 3 do
        ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.SPACE_AVAIL)
        for i = 0 to 127 do
            ctrl.Write32(SdhciReg.BUFFER_DATA, rdLe32 patM (b * 512 + i * 4))
    check "eMMC CMD25 sets DATA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    checkEq "eMMC CMD25 decrements BLOCK_COUNT to 0" 0us (ctrl.Read16 SdhciReg.BLOCK_COUNT)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.DATA_END)

    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 4us)
    sendCmd ctrl 18 32u r1Data (SdhciTrns.MULTI ||| SdhciTrns.BLK_CNT_EN ||| SdhciTrns.READ ||| SdhciTrns.AUTO_CMD12)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    let rbM = Array.zeroCreate<byte> (4 * 512)
    for b = 0 to 3 do
        ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.DATA_AVAIL)
        for i = 0 to 127 do
            wrLe32 rbM (b * 512 + i * 4) (ctrl.Read32 SdhciReg.BUFFER_DATA)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.DATA_END)
    check "eMMC CMD25/CMD18 multi-block round-trip matches" (rbM = patM)

    // CMD3 rejects RCA=0 on eMMC
    sendCmd ctrl 0 0u SdhciCmd.RESP_NONE 0us
    sendCmd ctrl 1 0x40300000u SdhciCmd.RESP_SHORT 0us
    sendCmd ctrl 2 0u (SdhciCmd.RESP_LONG ||| SdhciCmd.CRC_CHECK) 0us
    sendCmd ctrl 3 0u r1 0us
    check "eMMC CMD3 rejects RCA=0 with ILLEGAL_COMMAND" ((ctrl.Read32 SdhciReg.RESPONSE0 &&& SdStatus.ILLEGAL_COMMAND) <> 0u)

    // SDHC card ignores CMD1 with timeout
    let (sdCtrl, _, _, _, _) = setupReadyController (2L * 1024L * 1024L) id
    sendCmd sdCtrl 0 0u SdhciCmd.RESP_NONE 0us
    sdCtrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    sendCmd sdCtrl 1 0x40300000u SdhciCmd.RESP_SHORT 0us
    check "SDHC ignores CMD1 with CMD_TIMEOUT" ((sdCtrl.Read16 SdhciReg.ERR_INT_STATUS &&& SdhciErr.CMD_TIMEOUT) <> 0us)

[<EntryPoint>]
let main _ =
    printfn "=== FakeStorage SDHCI 3.0 Hardware Model Tests ==="
    testPciConfigAndCaps ()
    testClockHandshakeAndEnumeration ()
    testPioSingleAndMultiBlock ()
    testSdmaWithBoundarySplit ()
    testAdma2_32BitScatterGather ()
    testAdma2_64BitHighAddresses ()
    testAdma2ErrorReporting ()
    testIrqMaskingW1cIntxAndMsi ()
    testHotUnplugMidTransferAndReinsert ()
    testWriteProtectAndFaultInjection ()
    testSwResetRecovery ()
    testEmmcEnumerationAndData ()
    printfn "\nSummary: %d passed, %d failed (total %d)" passed failed (passed + failed)
    if failed = 0 then 0 else 1
