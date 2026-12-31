[<AutoOpen>]
module Sdhci

// Standard PCI SD host interface, one slot per function. Keep the bus in
// 1-bit default-speed mode and use PIO. SD v2+ and sector-addressed eMMC
// user areas only; no boot partitions, RPMB, voltage switching or tuning.
let private sdState = 0x24<regoff>
let private sdClock = 0x2C<regoff>
let private sdStatus = 0x30<regoff>
let private sdResponse = 0x10<regoff>
let private sdCommandDone = 1
let private sdTransferDone = 2
let private sdWriteReady = 0x10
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
let private sdSignal = 0x38<regoff>
let private sdErrors = 0x01FF0000

[<Struct>]
type private SdIrq = { Wait: IrqWait; Route: int }

let private sdBoot = { Wait = 0<irqwait>; Route = -1 }

let private sdRearm (irq: SdIrq) =
    if irq.Route >= 0 then ioapicRearmIntx irq.Route irq.Wait

// Short-interval polling step for SDHCI inhibit/reset/CMD13 loops (100 us -> 1 ms).
let sdPollStepUs (attempt: int) : int64 =
    if attempt < 10 then 100L else 1000L

// Inhibit and software reset have no interrupt of their own. At runtime
// poll in short bounded intervals (100 us -> 1 ms) up to the 100 ms deadline
// instead of sleeping the entire 100 ms on the first busy read.
let private sdClear irq host off mask =
    let limit = deadlineInMs 100L<ms>
    if irq.Wait = 0<irqwait> then waitMatched (regWait32 host off mask 0 limit)
    else
        let mutable ok = false
        let mutable gone = false
        let mutable attempt = 0
        while not ok && not gone do
            let value = regRd32 host off
            if isOnes32 value then gone <- true
            elif value &&& mask = 0 then ok <- true
            elif deadlinePassed limit then gone <- true
            else
                syncUntil Never (deadlineEarliest limit (deadlineInUs (sdPollStepUs attempt * 1L<us>))) |> ignore
                attempt <- attempt + 1
        ok

let private sdPresent host =
    let state = regRd32 host sdState
    not (isOnes32 state) && state &&& 0x30000 = 0x30000 // inserted and stable

// Present State bit 19 is the *level* of the WP pin: high means unlocked.
let private sdUnlocked host =
    let state = regRd32 host sdState
    not (isOnes32 state) && state &&& 0xB0000 = 0xB0000

// Card is still physically present, stable, and no removal event has latched.
let private sdCardLive host =
    if not (sdPresent host) then false
    else
        let status = regRd32 host sdStatus
        not (isOnes32 status) && status &&& sdRemoved = 0

let private sdStop host =
    if not (isOnes32 (regRd32 host sdState)) then
        regWr16 host sdClock 0
        regWr8 host 0x29<regoff> 0

// Clock divider encoding is half the divisor; zero bypasses the divider.
// v1/v2 allow powers of two only. v3+ have two more bits and any even divisor.
// Returns the encoded 16-bit Clock Control value (with Internal Clock Enable),
// or -1 on invalid parameters or unsupported divisor.
let sdClockEncode (version: int) (baseKhz: int) (targetKhz: int) : int =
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

let private sdSetClock host version baseKhz targetKhz =
    let clock = sdClockEncode version baseKhz targetKhz
    if clock < 0 || isOnes32 (regRd32 host sdState) then false
    else
        regWr16 host sdClock 0
        regWr16 host sdClock clock
        if waitMatched (regWait32 host sdClock 2 2 (deadlineInMs 20L<ms>)) then
            regWr16 host sdClock (clock ||| 4)
            true
        else false

// Classify an SDHCI Normal/Error Interrupt Status snapshot for `event`.
// Returns 1 = event matched cleanly, 0 = still pending, -1 = error/removed/disconnect.
// (sdError = 0x8000, sdRemoved = 0x80 -> 0x8080.)
let sdWaitState (status: int) (event: int) : int =
    if isOnes32 status then -1
    else
        let bits = status &&& (event ||| 0x8080)
        if bits = 0 then 0
        elif bits = event then 1
        else -1

// Only signal and ack the requested phase. Data-ready can arrive with
// command-complete, and removal must stay latched across a replacement.
let private sdWait irq host event =
    let limit = deadlineInMs 500L<ms>
    let mutable st = sdWaitState (regRd32 host sdStatus) event
    if irq.Wait = 0<irqwait> then
        // Synchronous card discovery before the scheduler starts.
        while st = 0 && not (deadlinePassed limit) do
            cpuRelax ()
            st <- sdWaitState (regRd32 host sdStatus) event
    elif st = 0 then
        regWr32 host sdSignal (sdErrors ||| sdRemoved ||| event)
        st <- sdWaitState (regRd32 host sdStatus) event
        let mutable rearm = false
        while st = 0 && not (deadlinePassed limit) do
            if rearm then sdRearm irq
            rearm <- syncUntil (WaitIrq irq.Wait) limit = 1
            st <- sdWaitState (regRd32 host sdStatus) event
        regWr32 host sdSignal 0
        if rearm then sdRearm irq
    if st <> 1 then false
    else
        regWr16 host sdStatus event
        true

let private sdCommand irq host index arg flags =
    if not (sdPresent host) || not (sdClear irq host sdState 3) ||
       (index = 24 && not (sdUnlocked host)) || regRd32 host sdStatus &&& (sdError ||| sdRemoved) <> 0 then false
    else
        if flags &&& sdData <> 0 then
            regWr16 host 0x04<regoff> 512
            regWr16 host 0x06<regoff> 1
        regWr16 host 0x0C<regoff> (if flags &&& sdData <> 0 && index <> 24 then 0x10 else 0)
        regWr32 host 0x08<regoff> arg
        regWr16 host 0x0E<regoff> ((index <<< 8) ||| flags)
        sdWait irq host sdCommandDone && (flags <> sdR1b || sdWait irq host sdTransferDone)

let private sdCardCommand irq host index arg flags =
    sdCommand irq host index arg flags && regRd32 host sdResponse &&& 0xFFFFE008 = 0

// Clear only command/data errors and consumed transfer events. A removal
// latch survives a line reset and invalidates this connection permanently.
let private sdResetLines irq host =
    if isOnes32 (regRd32 host sdState) then false
    else
        regWr8 host 0x2F<regoff> 6
        if not (sdClear irq host sdClock 0x06000000) then false
        else
            regWr32 host sdStatus 0x01FF0033
            sdCardLive host && regRd32 host sdStatus &&& sdError = 0

// SD/MMC OCR ready check: rejects disconnect (-1), busy (bit 31=0), or mismatched voltage window.
let sdOcrReady (ocr: int) (window: int) : bool =
    not (isOnes32 ocr) && ocr &&& 0x80000000 <> 0 && ocr &&& window <> 0

// Retry only plain transport timeout/CRC/end-bit errors with no removal, ADMA/current, or disconnect bits.
let sdReadRetryable (status: int) : bool =
    not (isOnes32 status) && status &&& 0x00770000 <> 0 && status &&& 0xFF880080 = 0

// SD ACMD41 or MMC CMD1: request high capacity without voltage switching.
let private sdPowerUp host window mmc =
    let limit = deadlineInMs 1100L<ms>
    let mutable ocr = 0
    let mutable ok = true
    while ok && ocr &&& 0x80000000 = 0 && not (deadlinePassed limit) do
        let appOk =
            if mmc then true
            elif not (sdCardCommand sdBoot host 55 0 sdR1) then false
            else
                let r1 = regRd32 host sdResponse
                not (isOnes32 r1) && r1 &&& 0x20 <> 0
        ok <- appOk && sdCommand sdBoot host (if mmc then 1 else 41) (0x40000000 ||| window) sdR3
        if ok then
            let raw = regRd32 host sdResponse
            if isOnes32 raw then ok <- false
            else
                ocr <- raw
                if ocr &&& 0x80000000 = 0 then spinUs 10000L<us>
    if ok && sdOcrReady ocr window then ocr else 0

// Pure CSD/CID parsers over SDHCI 120-bit R2 words (SDHCI omits CRC7 + end bit,
// so spec bit b sits at response bit b - 8).
let sdParseCsd (r3: int) (r2: int) (r1: int) (r0: int) (highCapacity: bool) : int64 =
    if isOnes32 r3 && isOnes32 r2 && isOnes32 r1 && isOnes32 r0 then 0L
    else
        let format = (r3 >>> 22) &&& 3
        let readLen = (r2 >>> 8) &&& 15
        if r2 &&& 0x4000 = 0 then 0L // no block-read command class (CCC bit 2)
        elif format = 1 && highCapacity && readLen = 9 then
            let size = (r1 >>> 8) &&& 0x3FFFFF
            (int64 size + 1L) * 1024L
        elif format = 0 && not highCapacity && readLen >= 9 && readLen <= 11 then
            let size = ((r2 &&& 3) <<< 10) ||| ((r1 >>> 22) &&& 1023)
            let mult = (r1 >>> 7) &&& 7
            (int64 size + 1L) <<< (mult + readLen - 7)
        else 0L

// Require the block-write command class (CCC bit 4), a 512-byte write length,
// and neither PERM_WRITE_PROTECT nor TMP_WRITE_PROTECT in the CSD.
let sdCsdWritable (r2: int) (r0: int) : bool =
    not (isOnes32 r2) && not (isOnes32 r0) &&
    r2 &&& 0x10000 <> 0 && (r0 >>> 14) &&& 15 = 9 && r0 &&& 0x30 = 0

// Extract (MID, OID, PSN) from a 120-bit SDHCI CID response (SD v2+ or eMMC).
let sdParseCid (r3: int) (r2: int) (r1: int) (r0: int) (mmc: bool) : struct (int * int * int) =
    if isOnes32 r3 && isOnes32 r2 && isOnes32 r1 && isOnes32 r0 then struct (0, 0, 0)
    elif mmc then
        let mid = (r3 >>> 16) &&& 0xFF
        let oid = r3 &&& 0xFF
        let psn = ((r1 &&& 0xFF) <<< 24) ||| ((r0 >>> 8) &&& 0xFFFFFF)
        struct (mid, oid, psn)
    else
        let mid = (r3 >>> 16) &&& 0xFF
        let oid = r3 &&& 0xFFFF
        let psn = ((r1 &&& 0xFFFF) <<< 16) ||| ((r0 >>> 16) &&& 0xFFFF)
        struct (mid, oid, psn)

let private sdCapacity host highCapacity =
    sdParseCsd (regRd32 host 0x1C<regoff>) (regRd32 host 0x18<regoff>) (regRd32 host 0x14<regoff>) (regRd32 host sdResponse) highCapacity

let private sdCanWrite host =
    sdCsdWritable (regRd32 host 0x18<regoff>) (regRd32 host sdResponse) && sdUnlocked host

let private sdReadBlock irq host cmd arg data =
    if not (sdCardCommand irq host cmd arg (sdR1 ||| sdData) && sdWait irq host sdReadReady) then false
    else
        let state = regRd32 host sdState
        if isOnes32 state || state &&& 0x800 = 0 then false
        else
            for i = 0 to 127 do
                kWr32 data (i * 4<bytes>) (regRd32 host 0x20<regoff>)
            sdWait irq host sdTransferDone && sdCardLive host

// In MMC mode the host assigns the RCA. CMD8 is now a data transfer, not
// SD SEND_IF_COND. SEC_COUNT is little-endian and counts 512-byte sectors.
let private mmcIdentify host version baseKhz window =
    let rca = 1 <<< 16
    if sdPowerUp host window true &&& 0xE0000000 <> 0xC0000000 ||
       not (sdCommand sdBoot host 2 0 sdR2) then struct (0L, 0, 0, 0)
    else
        let struct (mid, oid, psn) =
            sdParseCid (regRd32 host 0x1C<regoff>) (regRd32 host 0x18<regoff>) (regRd32 host 0x14<regoff>) (regRd32 host sdResponse) true
        if not (sdCardCommand sdBoot host 3 rca sdR1 && sdCommand sdBoot host 9 rca sdR2) ||
           (regRd32 host 0x1C<regoff> >>> 18) &&& 15 <> 4 ||
           not (sdCardCommand sdBoot host 7 rca sdR1b) then struct (0L, 0, 0, 0)
        else
            let ext = pageAllocK ()
            if kIsNull ext then struct (0L, 0, 0, 0)
            else
                let blocks =
                    if sdReadBlock sdBoot host 8 0 ext && kRd8 ext 192<bytes> >= 2 &&
                       kRd8 ext 179<bytes> &&& 7 = 0 && kRd8 ext 61<bytes> = 0 then
                        u32ToI64 (kRd32 ext 212<bytes>)
                    else 0L
                pageFreeK ext
                if blocks > 4194304L && sdSetClock host version baseKhz 20000 && sdCardLive host then
                    struct (blocks, mid, oid, psn)
                else struct (0L, 0, 0, 0)

[<Struct>]
type private SdCard =
    { Blocks: int64; SectorAddressed: bool; Rca: int; Mmc: bool; Writable: bool
      Mid: int; Oid: int; Psn: int }

let private sdIdentify host version baseKhz window embedded =
    if not (sdCommand sdBoot host 0 0 0) then None
    elif embedded || not (sdCommand sdBoot host 8 0x1AA sdR1) then
        // Removable-type hosts can also be wired to eMMC. Only a plain
        // command timeout in idle permits a protocol change, not a CRC error.
        if embedded || (regRd32 host sdStatus &&& 0xFFFF0080 = 0x10000 &&
                        sdResetLines sdBoot host && sdCommand sdBoot host 0 0 0) then
            let struct (blocks, mid, oid, psn) = mmcIdentify host version baseKhz window
            if blocks = 0L then None
            else Some { Blocks = blocks; SectorAddressed = true; Rca = 1 <<< 16; Mmc = true; Writable = false
                        Mid = mid; Oid = oid; Psn = psn }
        else None
    elif regRd32 host sdResponse &&& 0xFFF <> 0x1AA then None
    else
        let ocr = sdPowerUp host window false
        let hc = ocr &&& 0x40000000 <> 0
        if ocr = 0 || not (sdCommand sdBoot host 2 0 sdR2) then None
        else
            let struct (mid, oid, psn) =
                sdParseCid (regRd32 host 0x1C<regoff>) (regRd32 host 0x18<regoff>) (regRd32 host 0x14<regoff>) (regRd32 host sdResponse) false
            if not (sdCommand sdBoot host 3 0 sdR1) then None
            else
                let r6 = regRd32 host sdResponse
                let rca = r6 &&& 0xFFFF0000
                if rca = 0 || r6 &&& 0xE000 <> 0 || not (sdCommand sdBoot host 9 rca sdR2) then None
                else
                    let blocks = sdCapacity host hc
                    let writable = sdCanWrite host
                    if blocks > 0L && sdCardCommand sdBoot host 7 rca sdR1b &&
                       (hc || sdCardCommand sdBoot host 16 512 sdR1) && sdSetClock host version baseKhz 25000 && sdCardLive host then
                        Some { Blocks = blocks; SectorAddressed = hc; Rca = rca; Mmc = false; Writable = writable
                               Mid = mid; Oid = oid; Psn = psn }
                    else None

// No card cache is enabled. Fence a synchronous write (or explicit flush)
// with SEND_STATUS, including late programming errors, not just host TC.
let private sdReady irq host rca =
    let limit = deadlineInMs 500L<ms>
    let mutable ready = false
    let mutable failed = false
    let mutable attempt = 0
    while not ready && not failed do
        if not (sdCardCommand irq host 13 rca sdR1) then failed <- true
        elif regRd32 host sdResponse &&& 0x1F00 = 0x0900 then ready <- sdCardLive host; failed <- not ready
        elif deadlinePassed limit then failed <- true
        elif irq.Wait = 0<irqwait> then
            spinUs (sdPollStepUs attempt * 1L<us>)
            attempt <- attempt + 1
        else
            syncUntil Never (deadlineEarliest limit (deadlineInUs (sdPollStepUs attempt * 1L<us>))) |> ignore
            attempt <- attempt + 1
    ready

let private sdTransfer irq host (card: SdCard) write lba data =
    let arg = if card.SectorAddressed then int lba else int (lba * 512L)
    if not write then
        if sdReadBlock irq host 17 arg data then true
        else
            // One retry only for transport timeout/CRC/end-bit errors on the
            // same selected card. No power cycle, reselect or write replay.
            let status = regRd32 host sdStatus
            sdReadRetryable status &&
            sdPresent host && sdResetLines irq host && sdReady irq host card.Rca && sdReadBlock irq host 17 arg data
    elif not (sdCardCommand irq host 24 arg (sdR1 ||| sdData) && sdWait irq host sdWriteReady) then false
    else
        let state = regRd32 host sdState
        if isOnes32 state || state &&& 0x400 = 0 then false
        else
            for i = 0 to 127 do
                regWr32 host 0x20<regoff> (kRd32 data (i * 4<bytes>))
            sdWait irq host sdTransferDone && sdCardLive host && sdReady irq host card.Rca

// Neither the test switch nor a disk label grants write access. A separate
// fw_cfg file must match this run's fixture: "RBTSDW01", 16 nonce bytes,
// "END!". LBA 1 carries that record followed by the big-endian block count.
let private sdTestMedia key p blocks =
    fwcfgSel key
    let mutable ok = fwcfgBE 4 = 0x52425453 && fwcfgBE 4 = 0x44573031 &&
                     be32 p 0<bytes> = 0x52425453 && be32 p 4<bytes> = 0x44573031
    let mutable nonzero = false
    for i = 8 to 23 do
        let b = fwcfgByte ()
        if b <> 0 then nonzero <- true
        if b <> kRd8 p (i * 1<bytes>) then ok <- false
    ok && nonzero && fwcfgBE 4 = 0x454E4421 && be32 p 24<bytes> = 0x454E4421 &&
    be64 p 28<bytes> = blocks

let private sdRequest irq host (card: SdCard) m =
    let blocks = card.Blocks
    let p = msgPayloadK m
    let op = kRd64 p (REQ_OP * 1<bytes>)
    let lba = bdevReqLba64 m
    let count = kRd64 p (REQ_CNT * 1<bytes>)
    if kRd64 p (REQ_UNIT * 1<bytes>) <> 0L then BDEV_EINVAL
    elif not card.Writable && (op = int64 BDEV_WRITE || op = int64 BDEV_FLUSH) then BDEV_EROFS
    elif op = int64 BDEV_FLUSH then
        if lba <> 0L || count <> 0L || kRd64 p (REQ_BUF * 1<bytes>) <> 0L ||
           kRd64 p (REQ_BOFF * 1<bytes>) <> 0L then BDEV_EINVAL
        elif sdReady irq host card.Rca then 0 else sdIoError
    elif op <> int64 BDEV_READ && op <> int64 BDEV_WRITE then BDEV_EINVAL
    elif lba < 0L || count < 0L || lba > blocks || count > blocks - lba then BDEV_EBOUNDS
    elif count > int64 sdMaxBlocks then BDEV_EINVAL
    elif not (sdCardLive host) then sdIoError
    elif count = 0L then 0
    // Only the last two sectors of an authorized fixture are scratch space.
    elif op = int64 BDEV_WRITE && lba < blocks - 2L then BDEV_EROFS
    else
        let mutable result = bdevAccept m (int count * 512)
        if result = 0 then
            let data = bdevReqAddrK m
            let write = op = int64 BDEV_WRITE
            let mutable i = 0
            while i < int count && result = 0 do
                if not (sdTransfer irq host card write (lba + int64 i) (kAdd data (i * 512<bytes>))) then result <- sdIoError
                i <- i + 1
        result

let private sdBindWithAcpi (acpi: AcpiClient option) b =
    pciIntxDisable b
    let irq = irqWaitAlloc ()
    if msiProgram b (irqWaitVector irq) (rtLapicId ()) then
        { Wait = irq; Route = -1 }
    else
        let route = pciIntxRoute acpi b
        let cmd = pciRd16 b 4<regoff>
        if cmd <> 0xFFFF && route >= 0 && ioapicBindIntx route irq then
            pciWr16 b 4<regoff> (cmd &&& ~~~0x400)
            { Wait = irq; Route = route }
        else
            irqWaitFree irq true |> ignore
            sdBoot

let private sdBind b = sdBindWithAcpi None b

let private sdRelease b irq =
    let stopped =
        if irq.Route >= 0 then
            pciIntxDisable b
            ioapicUnbindIntx irq.Route irq.Wait
            true
        else
            let cap = pciCapFind b 0x05
            if cap = 0<regoff> then false
            else
                let off = cap + 2<regoff>
                let ctl = pciRd16 b off
                if ctl <> 0xFFFF then pciWr16 b off (ctl &&& ~~~1)
                pciRd16 b off &&& 1 = 0
    irqWaitFree irq.Wait stopped |> ignore

let private sdServe (host, card, req, b, irq0, acpi) =
    let irq =
        if Option.isSome acpi && irq0.Route >= 0 then
            let newRoute = pciIntxRoute acpi b
            if newRoute >= 0 && newRoute <> irq0.Route then
                pciIntxDisable b
                ioapicUnbindIntx irq0.Route irq0.Wait
                if ioapicBindIntx newRoute irq0.Wait then
                    let cmd = pciRd16 b 4<regoff>
                    if cmd <> 0xFFFF then pciWr16 b 4<regoff> (cmd &&& ~~~0x400)
                    { Wait = irq0.Wait; Route = newRoute }
                else
                    ioapicBindIntx irq0.Route irq0.Wait |> ignore
                    let cmd = pciRd16 b 4<regoff>
                    if cmd <> 0xFFFF then pciWr16 b 4<regoff> (cmd &&& ~~~0x400)
                    irq0
            else irq0
        else irq0
    acpiCloseClient acpi
    let mutable online = true
    let request = Recv req
    let active = Choose(Wrap(WaitIrq irq.Wait, fun _ -> -2), request)
    let mutable running = true
    while running do
        let m = sync (if online then active else request) 0
        if m = -2 then sdRearm irq
        elif m <= 0 then running <- false
        else
            let result = if online then sdRequest irq host card m else sdIoError
            if online && result = sdIoError then
                // Do not let a replacement card inherit the old partition routes.
                online <- false
                sdStop host
                sdRelease b irq
            bdevComplete m result
    if online then
        sdStop host
        sdRelease b irq
    ringFree req

let private sdPublishWithAcpi (acpi: AcpiClient option) host (card: SdCard) ctrl =
    let req = ringCreate 64
    if req = 0 then false
    else
        let b = pciEntBdf ctrl
        let irq = sdBindWithAcpi acpi b
        let wire child =
            match acpiBindClient acpi child with
            | Some client -> Some (host, card, req, b, irq, client)
            | None -> None
        let identity =
            if irq.Wait = 0<irqwait> then
                putS "[SDHCI] no usable interrupt route\n"
                0L<procidentity>
            else spawnWithEndpointWiring "sdhci" 0 (Rt.heapSize 1048576L<bytes>) 0L<bytes> wire sdServe
        if identity = 0L<procidentity> then
            if irq.Wait <> 0<irqwait> then sdRelease b irq
            ringFree req
            false
        else
            ringSetReaderSerial req (procSerialOf (int (procIdentityPid identity)))
            // Never expose the scratch exception as a writable partition grant.
            let d = bdevRegister64 BDEV_SDHCI req 0 512 card.Blocks sdMaxBlocks ctrl BDEV_READ_ONLY
            if d < 0 then
                ringTryWriteWake req 0 |> ignore
                false
            else
                putSel card.Writable "[SDHCI] test-tail bdev=" "[SDHCI] read-only bdev="
                putd d
                if card.Mmc then putS " eMMC user blocks="
                else putSel card.SectorAddressed " SDHC/SDXC blocks=" " SDSC blocks="
                putdU card.Blocks
                nl ()
                true

let private sdAuthorizeWithAcpi (acpi: AcpiClient option) host (card: SdCard) ctrl =
    let key =
        if card.Writable && fwcfgFind "opt/fsc/sdhci-test" <> 0 then fwcfgFind "opt/fsc/sdhci-write-test"
        else 0
    let page = if key <> 0 then pageAllocK () else kptrNull
    let publish writable =
        if not (sdCardLive host) then false
        else
            sdPublishWithAcpi acpi host { Blocks = card.Blocks; SectorAddressed = card.SectorAddressed
                                          Rca = card.Rca; Mmc = card.Mmc; Writable = writable
                                          Mid = card.Mid; Oid = card.Oid; Psn = card.Psn } ctrl
    if kIsNull page then publish false
    else
        let read = card.Blocks > 1L && sdTransfer sdBoot host card false 1L page
        let authorized = read && sdTestMedia key page card.Blocks
        pageFreeK page
        read && publish authorized

let private sdProbeWithAcpi (acpi: AcpiClient option) b host ctrl =
    let version = regRd8 host 0xFE<regoff>
    let caps = regRd32 host 0x40<regoff>
    let baseKhz = ((caps >>> 8) &&& (if version < 2 then 63 else 255)) * 1000
    let at33 = caps &&& 0x01000000 <> 0
    let window = if at33 then 0x00300000 else 0x00060000
    let power = if at33 then 0x0E else 0x0C
    let slotType = if version < 2 then 0 else (caps >>> 30) &&& 3
    if version <= 5 && baseKhz > 0 && caps &&& 0x03000000 <> 0 &&
       slotType <= 1 && sdPresent host then
        ioStopMaster b
        regWr8 host 0x2F<regoff> 1 // reset all, including any firmware DMA setup
        if waitMatched (regWait32 host sdClock 0x01000000 0 (deadlineInMs 100L<ms>)) then
            sdStop host
            spinUs 2000L<us>
            regWr32 host sdSignal 0
            regWr32 host 0x34<regoff> (sdErrors ||| sdRemoved ||| sdReadReady ||| sdWriteReady ||| sdTransferDone ||| sdCommandDone)
            regWr8 host 0x2E<regoff> 0x0E
            regWr8 host 0x29<regoff> power
            regWr8 host 0x29<regoff> (power ||| 1)
            spinUs 10000L<us>
            let mutable published = false
            if sdSetClock host version baseKhz 400 then
                spinUs 1000L<us> // at least 74 card clocks before CMD0
                match sdIdentify host version baseKhz window (slotType = 1) with
                | Some card when sdCardLive host -> published <- sdAuthorizeWithAcpi acpi host card ctrl
                | _ -> ()
            if not published then sdStop host

let sdhciInitWithAcpi (acpi: AcpiClient option) =
    let mutable i = pciFindClass 8 5 -1 0
    while i >= 0 do
        let b = pciEntBdf i
        let slots = pciRd8 b 0x40<regoff>
        // PCI slot-info: bits 6:4 count minus one, bits 2:0 first BAR.
        if pciHdrOf i = 0 && (pciClassOf i &&& 255) <= 1 && slots &&& 0x70 = 0 && (slots &&& 7) < 6 then
            let bar = pciBarOf b (slots &&& 7)
            if barIsMem bar && not (barPrefetch bar) && barPhys bar <> paddrOf 0L && barBytes bar >= 256L<bytes> then
                let mapped = barMap bar
                if mapped <> mmioOf 0L then
                    pciEnable b true false false
                    sdProbeWithAcpi acpi b mapped i
        i <- pciFindClass 8 5 -1 (i + 1)

let sdhciInit () = sdhciInitWithAcpi None

// Optional storage-manager client, not a private controller test path. The
// Linux oracle computes the same CRCs via mmcblk on sparse fixtures.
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
           bdevRequest64 d BDEV_READ 0L 2 buf 3584 reply <> BDEV_EINVAL then
            failwith "SDHCI bounds check failed"
        let tail = blocks - 2L
        let flush = bdevRequest64 d BDEV_FLUSH 0L 0 0 0 reply
        if flush = BDEV_EROFS then
            if bdevRequest64 d BDEV_WRITE tail 1 buf 0 reply <> BDEV_EROFS then
                failwith "SDHCI read-only check failed"
            putS "[SDHCI] bounds and read-only PASS\n"
        else
            if flush <> 0 ||
               bdevRequest64 d BDEV_FLUSH 0L 0 buf 0 reply <> BDEV_EINVAL ||
               bdevRequest64 d BDEV_WRITE (tail - 1L) 2 buf 0 reply <> BDEV_EROFS ||
               bdevRequest64 d BDEV_WRITE (tail + 1L) 2 buf 0 reply <> BDEV_EBOUNDS ||
               bdevRequest64 d BDEV_WRITE tail 2 buf 3584 reply <> BDEV_EINVAL then
                failwith "SDHCI write limits failed"
            let src = kAdd (bufAddrPtr buf) 512<bytes>
            for i = 0 to 255 do
                kWr32 src (i * 4<bytes>) (0x53440000 ^^^ int blocks ^^^ i)
            if bdevRequest64 d BDEV_WRITE tail 2 buf 512 reply <> 0 ||
               bdevRequest64 d BDEV_FLUSH 0L 0 0 0 reply <> 0 then
                failwith "SDHCI write or flush failed"
            kZero src 1024<bytes>
            readCrc tail 2
            for i = 0 to 255 do
                if kRd32 src (i * 4<bytes>) <> (0x53440000 ^^^ int blocks ^^^ i) then
                    failwith "SDHCI readback mismatch"
            putS "[SDHCI] bounded write, flush and readback PASS\n"
        bdevBufFree buf
