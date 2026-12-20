[<AutoOpen>]
module Sdhci

// Standard PCI SD host interface, one removable slot per function. Keep the
// bus in 1-bit default-speed mode and use PIO: no DMA grants or interrupt
// routing are needed. Only SD memory cards answering SEND_IF_COND are claimed;
// no eMMC, SDIO-only cards, voltage switching, vendor tuning or hot insertion.
let private sdState = 0x24<regoff>
let private sdClock = 0x2C<regoff>
let private sdStatus = 0x30<regoff>
let private sdResponse = 0x10<regoff>
let private sdCommandDone = 1
let private sdTransferDone = 2
let private sdReadReady = 0x20
let private sdRemoved = 0x80
let private sdError = 0x8000
let private sdR1 = 0x1A       // short, CRC and command index checked
let private sdR1b = 0x1B     // as above with DAT0 busy
let private sdR2 = 0x09      // long, CRC checked, no command index
let private sdR3 = 0x02      // OCR, no CRC or command index
let private sdData = 0x20
let private sdMaxBlocks = 256
let private sdIoError = 0x040000 // bdev hardware error (sense key 4)

let private sdPresent host =
    let state = regRd32 host sdState
    not (isOnes32 state) && state &&& 0x30000 = 0x30000 // inserted and stable

let private sdStop host =
    if not (isOnes32 (regRd32 host sdState)) then
        regWr16 host sdClock 0
        regWr8 host 0x29<regoff> 0

// Clock divider encoding is half the divisor; zero bypasses the divider.
// v1/v2 allow powers of two only. v3+ have two more bits and any even divisor.
let private sdSetClock host version baseKhz targetKhz =
    let mutable divisor = 1
    while divisor * targetKhz < baseKhz do
        if version < 2 then divisor <- divisor * 2
        elif divisor = 1 then divisor <- 2
        else divisor <- divisor + 2
    if divisor > (if version < 2 then 256 else 2046) then false
    else
        let half = divisor / 2
        let clock = ((half &&& 255) <<< 8) ||| ((half >>> 8) <<< 6) ||| 1
        regWr16 host sdClock 0
        regWr16 host sdClock clock
        if waitMatched (regWait32 host sdClock 2 2 (deadlineInMs 20L<ms>)) then
            regWr16 host sdClock (clock ||| 4)
            true
        else false

// Interrupt status latches even though IRQ signalling is disabled. Only ack
// the consumed event: data-ready can arrive with command-complete. Never ack
// removal during I/O, even if the slot already contains another card.
let private sdWait host event =
    let limit = deadlineInMs 500L<ms>
    let mutable status = regRd32 host sdStatus
    while status &&& (event ||| sdError ||| sdRemoved) = 0 && not (deadlinePassed limit) do
        cpuRelax ()
        status <- regRd32 host sdStatus
    if status &&& (event ||| sdError ||| sdRemoved) <> event then false
    else
        regWr16 host sdStatus event
        true

let private sdCommand host index arg flags =
    if not (sdPresent host) || regRd32 host sdStatus &&& (sdError ||| sdRemoved) <> 0 ||
       not (waitMatched (regWait32 host sdState 3 0 (deadlineInMs 100L<ms>))) then false
    else
        if flags &&& sdData <> 0 then
            regWr16 host 0x04<regoff> 512
            regWr16 host 0x06<regoff> 1
            regWr16 host 0x0C<regoff> 0x10 // single-block PIO read
        else regWr16 host 0x0C<regoff> 0
        regWr32 host 0x08<regoff> arg
        regWr16 host 0x0E<regoff> ((index <<< 8) ||| flags)
        sdWait host sdCommandDone && (flags <> sdR1b || sdWait host sdTransferDone)

let private sdCardCommand host index arg flags =
    sdCommand host index arg flags && regRd32 host sdResponse &&& 0xFFFFE008 = 0

// ACMD41: request high capacity, never request a switch to 1.8 V. Poll only
// while the card is legitimately powering up; a transport error is terminal.
let private sdPowerUp host window =
    let limit = deadlineInMs 1100L<ms>
    let mutable ocr = 0
    let mutable ok = true
    while ok && ocr &&& 0x80000000 = 0 && not (deadlinePassed limit) do
        ok <- sdCardCommand host 55 0 sdR1 && regRd32 host sdResponse &&& 0x20 <> 0 &&
              sdCommand host 41 (0x40000000 ||| window) sdR3
        if ok then
            ocr <- regRd32 host sdResponse
            if ocr &&& 0x80000000 = 0 then spinUs 10000L<us>
    if ok && ocr &&& 0x80000000 <> 0 && ocr &&& window <> 0 then ocr else 0

// SDHCI omits the low CRC/end byte of a 136-bit response. Thus CSD bit
// 8 is response bit 0. Check OCR.CCS against CSD_STRUCTURE before deciding
// whether CMD17 takes byte addresses (v1 CSD) or sector addresses (v2).
let private sdCapacity host highCapacity =
    let format = (regRd32 host 0x1C<regoff> >>> 22) &&& 3
    let upper = regRd32 host 0x18<regoff>
    let lower = regRd32 host 0x14<regoff>
    let readLen = (upper >>> 8) &&& 15
    if upper &&& 0x4000 = 0 then 0L // no block-read command class
    elif format = 1 && highCapacity && readLen = 9 then
        let size = (lower >>> 8) &&& 0x3FFFFF
        (int64 size + 1L) * 1024L
    elif format = 0 && not highCapacity && readLen >= 9 && readLen <= 11 then
        let size = ((upper &&& 3) <<< 10) ||| ((lower >>> 22) &&& 1023)
        let mult = (lower >>> 7) &&& 7
        (int64 size + 1L) <<< (mult + readLen - 7)
    else 0L

let private sdIdentify host version baseKhz window =
    if not (sdCommand host 0 0 0 && sdCommand host 8 0x1AA sdR1) ||
       regRd32 host sdResponse &&& 0xFFF <> 0x1AA then struct (0L, false)
    else
        let ocr = sdPowerUp host window
        let hc = ocr &&& 0x40000000 <> 0
        if ocr = 0 || not (sdCommand host 2 0 sdR2 && sdCommand host 3 0 sdR1) then struct (0L, false)
        else
            let r6 = regRd32 host sdResponse
            let rca = r6 &&& 0xFFFF0000
            if rca = 0 || r6 &&& 0xE000 <> 0 || not (sdCommand host 9 rca sdR2) then struct (0L, false)
            else
                let blocks = sdCapacity host hc
                if blocks > 0L && sdCardCommand host 7 rca sdR1b &&
                   (hc || sdCardCommand host 16 512 sdR1) && sdSetClock host version baseKhz 25000 then
                    struct (blocks, hc)
                else struct (0L, false)

let private sdRead host hc lba dst =
    let arg = if hc then int lba else int (lba * 512L)
    if not (sdCardCommand host 17 arg (sdR1 ||| sdData) && sdWait host sdReadReady) ||
       regRd32 host sdState &&& 0x800 = 0 then false
    else
        for i = 0 to 127 do
            kWr32 dst (i * 4<bytes>) (regRd32 host 0x20<regoff>)
        sdWait host sdTransferDone && sdPresent host

let private sdRequest host hc blocks m =
    let p = msgPayloadK m
    let op = kRd64 p (REQ_OP * 1<bytes>)
    let lba = bdevReqLba64 m
    let count = kRd64 p (REQ_CNT * 1<bytes>)
    if kRd64 p (REQ_UNIT * 1<bytes>) <> 0L then BDEV_EINVAL
    elif op = int64 BDEV_WRITE || op = int64 BDEV_FLUSH then BDEV_EROFS
    elif op <> int64 BDEV_READ then BDEV_EINVAL
    elif lba < 0L || count < 0L || lba > blocks || count > blocks - lba then BDEV_EBOUNDS
    elif count > int64 sdMaxBlocks then BDEV_EINVAL
    elif count = 0L then 0
    else
        let mutable result = bdevAccept m (int count * 512)
        if result = 0 then
            let dst = bdevReqAddrK m
            let mutable i = 0
            while i < int count && result = 0 do
                if not (sdRead host hc (lba + int64 i) (kAdd dst (i * 512<bytes>))) then result <- sdIoError
                i <- i + 1
        result

let private sdServe (host, hc, blocks, req) =
    let mutable online = true
    let mutable m = sync (Recv req) 0
    while m > 0 do
        let result = if online then sdRequest host hc blocks m else sdIoError
        if online && result = sdIoError then
            // Do not let a replacement card inherit the old partition routes.
            online <- false
            sdStop host
        bdevComplete m result
        m <- sync (Recv req) 0
    ringFree req

let private sdPublish host hc blocks ctrl =
    let req = ringCreate 64
    if req = 0 then false
    else
        let identity = Rt.spawnWithIdentity "sdhci" 0 (Rt.heapSize 1048576L<bytes>) 0L<bytes> (host, hc, blocks, req) sdServe
        if identity = 0L<procidentity> then
            ringFree req
            false
        else
            ringSetReaderSerial req (procSerialOf (int (procIdentityPid identity)))
            let d = bdevRegister64 BDEV_SDHCI req 0 512 blocks sdMaxBlocks ctrl BDEV_READ_ONLY
            if d < 0 then
                ringTryWriteWake req 0 |> ignore
                false
            else
                putS "[SDHCI] read-only bdev="
                putd d
                putSel hc " SDHC/SDXC blocks=" " SDSC blocks="
                putdU blocks
                nl ()
                true

let private sdProbe b host ctrl =
    let version = regRd8 host 0xFE<regoff>
    let caps = regRd32 host 0x40<regoff>
    let baseKhz = ((caps >>> 8) &&& (if version < 2 then 63 else 255)) * 1000
    let at33 = caps &&& 0x01000000 <> 0
    let window = if at33 then 0x00300000 else 0x00060000
    let power = if at33 then 0x0E else 0x0C
    if version <= 5 && baseKhz > 0 && caps &&& 0x03000000 <> 0 &&
       (version < 2 || caps &&& 0xC0000000 = 0) && sdPresent host then
        ioStopMaster b
        regWr8 host 0x2F<regoff> 1 // reset all, including any firmware DMA setup
        if waitMatched (regWait32 host sdClock 0x01000000 0 (deadlineInMs 100L<ms>)) then
            sdStop host
            spinUs 2000L<us>
            regWr32 host 0x38<regoff> 0
            regWr32 host 0x34<regoff> (0x01FF0000 ||| sdRemoved ||| sdReadReady ||| sdTransferDone ||| sdCommandDone)
            regWr8 host 0x2E<regoff> 0x0E
            regWr8 host 0x29<regoff> power
            regWr8 host 0x29<regoff> (power ||| 1)
            spinUs 10000L<us>
            let mutable published = false
            if sdSetClock host version baseKhz 400 then
                spinUs 1000L<us> // at least 74 card clocks before CMD0
                let struct (blocks, hc) = sdIdentify host version baseKhz window
                if blocks > 0L then published <- sdPublish host hc blocks ctrl
            if not published then sdStop host

let sdhciInit () =
    let mutable i = pciFindClass 8 5 -1 0
    while i >= 0 do
        let b = pciEntBdf i
        let slots = pciRd8 b 0x40<regoff>
        // PCI slot-info: bits 6:4 count minus one, bits 2:0 first BAR.
        if pciHdrOf i = 0 && (pciClassOf i &&& 255) <= 1 && slots &&& 0x70 = 0 && (slots &&& 7) < 6 then
            let bar = pciBarOf b (slots &&& 7)
            if barIsMem bar && not (barPrefetch bar) && barPhys bar <> paddrOf 0L && barBytes bar >= 256L<bytes> then
                pciEnable b true false false
                sdProbe b (barMap bar) i
        i <- pciFindClass 8 5 -1 (i + 1)

// Optional storage-manager client, not a private controller test path. The
// Linux oracle computes the same CRCs via mmcblk on the two sparse fixtures.
let sdhciCheck d reply =
    if fwcfgFind "opt/fsc/sdhci-test" <> 0 then
        let blocks = bdevNumBlocks64 d
        let buf = bdevBufAlloc 4096
        if buf = 0 then failwith "SDHCI test buffer allocation failed"
        let readCrc lba count =
            if bdevRequest64 d BDEV_READ lba count buf 512 reply <> 0 then failwith "SDHCI test read failed"
            let crc = crc32UpdateK u32Mask (kAdd (bufAddrPtr buf) 512<bytes>) (count * 512) ^^^ u32Mask
            putS "[SDHCI-CHECK] blocks="
            putdU blocks
            putS " lba="
            putdU lba
            putS " count="
            putd count
            putS " crc="
            putxFrom (int64 crc) 28
            nl ()
        readCrc 0L 1
        readCrc 4095L 2
        readCrc (blocks - 1L) 1
        if bdevRequest64 d BDEV_READ (blocks - 1L) 2 buf 0 reply <> BDEV_EBOUNDS ||
           bdevRequest64 d BDEV_READ 0L 2 buf 3584 reply <> BDEV_EINVAL ||
           bdevRequest64 d BDEV_WRITE 0L 1 buf 0 reply <> BDEV_EROFS then
            failwith "SDHCI bounds or read-only check failed"
        bdevBufFree buf
        putS "[SDHCI] bounds and read-only PASS\n"
