/// Pure deterministic edge-case checks for SDHCI CSD/CID/clock/wait/OCR/retry
/// helpers (drivers/storage/sdhci.fs), HDA power/mic/connection/CORB/RIRB/ring helpers
/// (drivers/audio/hda.fs), VT-d/AMD-Vi QI/command-ring/IR guards (os/vtd.fs, os/amdvi.fs,
/// os/iommu.fs), NVMe ring/CSTS/CC/PRP/LBAF helpers (drivers/storage/nvme.fs), AHCI
/// slot/PRD/bounds helpers (drivers/storage/ahci.fs), and xHCI TRB/event-ring/status/
/// port-state/transfer-splitting helpers (drivers/usb/xhci.fs). Verifies the copied
/// pure helper bodies appear verbatim in the kernel sources so they cannot drift.
///
/// Run: dotnet fsi models/usb/Core/Tests/PlatformPureTests.fsx

#load "../../../../lib/protocols/NvmeWire.fs"
#load "../../../../drivers/storage/NvmeActor.fs"

open System
open System.IO
open Actor

let private repoRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "..", ".."))

let private isOnes32 (v: int) = v = -1

// ---- Verbatim pure helpers from drivers/storage/sdhci.fs ----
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

let private sdWaitState (status: int) (event: int) : int =
    if isOnes32 status then -1
    else
        let bits = status &&& (event ||| 0x8080)
        if bits = 0 then 0
        elif bits = event then 1
        else -1

let private sdOcrReady (ocr: int) (window: int) : bool =
    not (isOnes32 ocr) && ocr &&& 0x80000000 <> 0 && ocr &&& window <> 0

let private sdReadRetryable (status: int) : bool =
    not (isOnes32 status) && status &&& 0x00770000 <> 0 && status &&& 0xFF880080 = 0

let private sdParseCsd (r3: int) (r2: int) (r1: int) (r0: int) (highCapacity: bool) : int64 =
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

let private sdCsdWritable (r2: int) (r0: int) : bool =
    not (isOnes32 r2) && not (isOnes32 r0) &&
    r2 &&& 0x10000 <> 0 && (r0 >>> 14) &&& 15 = 9 && r0 &&& 0x30 = 0

let private sdParseCid (r3: int) (r2: int) (r1: int) (r0: int) (mmc: bool) : struct (int * int * int) =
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

// ---- Verbatim pure helpers from drivers/audio/hda.fs ----
let private hdaCorbNext (wpos: int) : int =
    (wpos + 1) &&& 0xFF

let private hdaRirbNext (rawWp: int) (rpos: int) : int =
    if isOnes32 rawWp || rawWp = 0xFFFF then -2
    else
        let wp = rawWp &&& 0xFF
        let rp = rpos &&& 0xFF
        if wp = rp then -1 else (rp + 1) &&& 0xFF

let private hdaRirbStsClear (sts: int) : int =
    if isOnes32 sts || sts = 0xFF then 0 else sts &&& 5

let private hdaRingDelta (cur: int) (prev: int) (size: int) : int =
    if size <= 0 || isOnes32 cur || isOnes32 prev then -1
    elif cur < 0 || cur >= size || prev < 0 || prev >= size then -1
    else (cur - prev + size) % size

let private hdaDecodeConnections (dest: int[]) count (word: int) bits entries =
    if entries = 0 then count
    elif (bits <> 8 && bits <> 16) || count < 0 || count >= dest.Length || entries < 0 || entries > 32 / bits then -1
    else
        let mask = (1 <<< (bits - 1)) - 1
        let mutable n = count
        let mutable i = 0
        while i < entries && n >= 0 do
            let raw = word >>> (i * bits)
            let last = raw &&& mask
            let range = raw &&& (mask + 1) <> 0
            let first = if not range then last elif n = 0 then 0 else dest.[n - 1] + 1
            if first = 0 || first > last || last - first >= dest.Length - n then n <- -1
            else
                for v = first to last do
                    dest.[n] <- v
                    n <- n + 1
            i <- i + 1
        n

let private hdaPowerStateMatch (raw: int) (target: int) : int =
    if raw = -1 || (raw &&& 0x100) <> 0 || (target = 0 && (raw &&& 0x400) <> 0) then -1
    elif ((raw >>> 4) &&& 0xF) = (target &&& 0xF) then 1
    else 0

let private hdaPickHeadsetMic (dev: int) (conn: int) (caps: int) : int =
    if (caps &&& 0x200) <> 0 || conn = 1 then 0
    elif dev = 0xA && conn = 2 then 3   // fixed internal mic
    elif dev = 0xA then 2               // external / combo headset mic jack
    elif dev = 8 then 1                 // line-in fallback
    else 0

// ---- Verbatim pure helpers from os/vtd.fs ----
let private vtdQiHasSpace (head: int64) (tail: int) : bool =
    head >= 0L && head < 4096L && (head &&& 15L) = 0L &&
    tail >= 0 && tail < 4096 && (tail &&& 15) = 0 &&
    (let h = int head
     let next = (tail + 16) &&& 4095
     let finish = (next + 16) &&& 4095
     next <> h && finish <> h)

let private vtdFstsQiOk (fsts: int) : bool =
    not (isOnes32 fsts) && (fsts &&& 0x70) = 0

let private vtdGstsQiEnabled (gsts: int) : bool =
    not (isOnes32 gsts) && (gsts &&& 0x04000000) <> 0

let private vtdFstsPpf (fsts: int) : bool =
    not (isOnes32 fsts) && (fsts &&& 2) <> 0

let private vtdIrFaultMatch (fsts: int) (low: int64) (hi: int64) (rid: int) : bool =
    not (isOnes32 fsts) && low <> -1L && hi <> -1L &&
    (fsts &&& 3) = 2 && low = (1L <<< 48) &&
    (hi &&& 65535L) = int64 rid &&
    ((hi >>> 32) &&& 255L) = 0x26L &&
    (hi &&& (1L <<< 63)) <> 0L

// ---- Verbatim pure helpers from os/amdvi.fs ----
let private amdViStatusOk (status: int64) : bool =
    status <> -1L && (status &&& 0x19L) = 0x18L

let private amdViCmdHasSpace (headBytes: int64) (nextIdx: int) (pending: int) (count: int) : bool =
    headBytes >= 0L && headBytes < 4096L && (headBytes &&& 15L) = 0L &&
    nextIdx >= 0 && nextIdx < 256 &&
    pending >= 0 && count > 0 && pending + count < 256 &&
    (let headIdx = int (headBytes >>> 4)
     let mutable ok = true
     let mutable k = 1
     while k <= count && ok do
         if ((nextIdx + k) &&& 255) = headIdx then ok <- false
         k <- k + 1
     ok)

let private amdViEventOffsetValid (off: int64) : bool =
    off >= 0L && off < 32768L && (off &&& 15L) = 0L

let private amdViEventIsIrFault (word: int64) : bool =
    word <> -1L && ((word >>> 60) &&& 15L) = 8L

let private amdViIrFaultMatch (word: int64) (rid: int) : bool =
    amdViEventIsIrFault word && int (word &&& 0xFFFFL) = rid

// ---- Verbatim pure helpers from drivers/storage/nvme.fs ----
let private nvmeNextIdx (idx: int) (depth: int) : int =
    if depth <= 0 || idx < 0 || idx + 1 >= depth then 0 else idx + 1

let private nvmeNextCq (head: int) (phase: int) (depth: int) : struct (int * int) =
    if depth <= 0 || head < 0 then struct (0, phase &&& 1)
    elif head + 1 >= depth then struct (0, (phase &&& 1) ^^^ 1)
    else struct (head + 1, phase &&& 1)

let private nvmeCstsState (st: int) (want: int) : int =
    if isOnes32 st then -1
    elif (st &&& 1) = (want &&& 1) then 1
    else 0

let private nvmeCstsFatal (st: int) : bool =
    isOnes32 st || (st &&& 2) <> 0

let private nvmeCcDisableAction (cc: int) : int =
    if isOnes32 cc then -1
    elif (cc &&& 1) <> 0 then 1
    else 0

let private nvmePrpPlan (addr: int64) (bytes: int) : struct (int * int) =
    if (addr &&& 3L) <> 0L || bytes <= 0 then struct (0, 0)
    else
        let first = 4096 - int (addr &&& 4095L)
        if bytes <= first then struct (first, 0)
        elif bytes <= first + 4096 then struct (first, -1)
        else
            let pages = (bytes - first - 1) / 4096 + 1
            if pages > 512 then struct (0, 0)
            else struct (first, pages)

// ---- Verbatim pure helpers from drivers/storage/ahci.fs ----
let private ahciSlotValid (slot: int) (ncs: int) : bool =
    ncs >= 0 && ncs < 32 && slot >= 0 && slot <= ncs

let private ahciPrdDbc (bytes: int) : int =
    if bytes <= 0 || (bytes &&& 1) <> 0 || bytes > 0x400000 then -1
    else (bytes - 1) ||| (1 <<< 31)

let private ahciPrdOk (addr: int64) (bytes: int) (s64: bool) : bool =
    addr > 0L && (addr &&& 1L) = 0L &&
    bytes > 0 && (bytes &&& 1) = 0 && bytes <= 0x400000 &&
    (s64 || (addr <= 0x100000000L && int64 bytes <= 0x100000000L - addr))

let private ahciIoBoundsOk (lba: int64) (count: int64) (blocks: int64) (maxSectors: int) : bool =
    maxSectors > 0 && count >= 1L && count <= int64 maxSectors &&
    lba >= 0L && blocks >= 0L && lba <= blocks && count <= blocks - lba

// ---- Verbatim pure helpers from drivers/usb/xhci.fs ----
let private CC_SUCCESS = 1
let private CC_SHORT_PACKET = 13
let private USB_ESTALL = -32
let private USB_ENOSPC = -28
let private USB_EGONE = -19
let private USB_EPROTO = -71
let private USB_ETIMEDOUT = -110
let private USB_ECANCELED = -125

let private trbType (ctrl: int) = (ctrl >>> 10) &&& 0x3F
let private trbSlotId (ctrl: int) = (ctrl >>> 24) &&& 0xFF
let private trbCompCode (st: int) = (st >>> 24) &&& 0xFF

let private xhciNextTrb (idx: int) (size: int) : struct (int * bool) =
    if size <= 1 || idx < 0 then struct (0, false)
    elif idx + 1 >= size - 1 then struct (0, true)
    else struct (idx + 1, false)

let private xhciNextEvt (idx: int) (cycle: int) (size: int) : struct (int * int) =
    if size <= 0 || idx < 0 then struct (0, cycle &&& 1)
    elif idx + 1 >= size then struct (0, (cycle &&& 1) ^^^ 1)
    else struct (idx + 1, cycle &&& 1)

let private xhciStatusFault (status: int) : bool =
    isOnes32 status || (status &&& 0x1004) <> 0

let private xhciPortIsLost (status: int) (hasChild: bool) (failed: bool) : bool =
    hasChild && (isOnes32 status || (status &&& 1) = 0 || (status &&& (1 <<< 17)) <> 0 || (status &&& 2) = 0 || failed)

let private xhciPortResetAction (ps: int) (boot: bool) (forceReset: bool) : int =
    if isOnes32 ps || (ps &&& ((1 <<< 17) ||| 1)) <> 1 then -1
    elif boot || forceReset || (ps &&& 2) = 0 || ((ps >>> 10) &&& 0xF) < 4 then
        if ((ps >>> 10) &&& 0xF) >= 4 then 2 else 1
    else 0

let private xhciPortResetPending (ps: int) (resetChange: int) : bool =
    not (isOnes32 ps) && (ps &&& (resetChange ||| 1 ||| (1 <<< 17))) = 1

let private xhciPortReady (ps: int) (resetChange: int) : bool =
    if isOnes32 ps then false
    else
        let ready = 2 ||| 1 ||| resetChange
        (ps &&& ((1 <<< 17) ||| ready)) = ready

let private xhciBoundary64k (addr: int64) : int =
    65536 - int (addr &&& 0xFFFFL)

let private xhciBulkTrbCount (addr: int64) (len: int) (zlp: bool) : int =
    if len <= 0 then (if zlp then 1 else 0)
    else
        let room = xhciBoundary64k addr
        let extra =
            if len <= room then 0
            else (len - room - 1) / 65536 + 1
        1 + extra + (if zlp then 1 else 0)

let private xhciBulkChunkLen (addr: int64) (remaining: int) : int =
    if remaining <= 0 then 0
    else min remaining (xhciBoundary64k addr)

let private xhciTdSize (totalLen: int) (posAfter: int) (maxPacket: int) (last: bool) : int =
    if last || maxPacket <= 0 || totalLen <= 0 then 0
    else
        let packets = (totalLen - 1) / maxPacket + 1
        let donePkts = if posAfter <= 0 then 0 else posAfter / maxPacket
        let rem = packets - donePkts
        if rem <= 0 then 0
        elif rem > 31 then 31
        else rem

let private usbCcStatus (cc: int) =
    if cc = CC_SUCCESS || cc = CC_SHORT_PACKET then 0
    elif cc = 6 then USB_ESTALL
    elif cc = 0 then USB_ETIMEDOUT
    elif cc = 7 || cc = 8 then USB_ENOSPC
    elif cc >= 26 && cc <= 28 then USB_ECANCELED
    else USB_EPROTO

let private xhciEpReadyAction (epState: int) (needsDequeue: bool) (disconnected: bool) : int =
    if disconnected then -1
    elif epState = 2 then 1
    elif epState = 3 && needsDequeue then 2
    elif epState = 1 || epState = 3 then 0
    else -2

let private xhciEpStopAction (epState: int) (disconnected: bool) : int =
    if disconnected then -1
    elif epState = 2 then 1
    elif epState = 3 then 2
    elif epState = 1 then 3
    else -2

let private xhciEpPostStopAction (stopCc: int) (epStateAfter: int) (disconnected: bool) : int =
    if disconnected then -1
    elif stopCc = CC_SUCCESS then 2
    elif epStateAfter = 2 then 1
    elif stopCc = 19 && epStateAfter = 3 then 2
    else 0

let private XHCI_CC_TIMEOUT = 0
let private XHCI_CC_GONE = -1
let private XSPEED_LOW = 2
let private XSPEED_FULL = 1
let private XSPEED_HIGH = 3
let private XSPEED_SUPER = 4
let private USB_DESC_HUB = 0x29
let private CSW_SIG = 0x53425355

let private xhciWaitResult (found: bool) (cc: int) (gone: bool) : int =
    if found then cc
    elif gone then XHCI_CC_GONE
    else XHCI_CC_TIMEOUT

let private xhciEpCmdStatus (cc: int) (disconnected: bool) : int =
    if disconnected || cc = XHCI_CC_GONE then USB_EGONE
    else usbCcStatus cc

let private xhciEpCtxOffset (dci: int) (ctxSize: int) : int =
    if dci < 1 || dci > 31 || (ctxSize <> 32 && ctxSize <> 64) then -1
    else dci * ctxSize

let private xhciHubControlResult (cc: int) (resetCc: int) : int =
    if cc = 6 && resetCc = XHCI_CC_GONE then XHCI_CC_GONE
    else cc

let private xhciHidCtrlAction (cc: int) (disconnected: bool) : int =
    if disconnected || cc = XHCI_CC_GONE then XHCI_CC_GONE
    elif cc = CC_SUCCESS || cc = CC_SHORT_PACKET then 1
    elif cc = 6 then 2
    else 0

let private xhciHidBindAllowed (kind: int) (protoCc: int) (idleCc: int) (disconnected: bool) : bool =
    if disconnected || protoCc = XHCI_CC_GONE || idleCc = XHCI_CC_GONE then false
    elif kind = 5 then true
    elif kind = 1 || kind = 2 then protoCc = CC_SUCCESS
    else false

let private xhciConfigureEpResult (cc: int) (disconnected: bool) : int =
    if disconnected || cc = XHCI_CC_GONE then XHCI_CC_GONE
    else cc

let private xhciUsbClsProbeAction (cc: int) (disconnected: bool) (allowShort: bool) : int =
    if disconnected || cc = XHCI_CC_GONE then XHCI_CC_GONE
    elif cc = CC_SUCCESS || (allowShort && cc = CC_SHORT_PACKET) then 1
    else 0

let private xhciHubDebounceAction (cutoffPassed: bool) (statusOk: bool) (statusGone: bool) (changed: bool) (level: int) (prevLevel: int) (clearOk: bool) (clearGone: bool) (stablePassed: bool) : int =
    if cutoffPassed then 3
    elif statusGone then XHCI_CC_GONE
    elif not statusOk then 4
    elif changed && clearGone then XHCI_CC_GONE
    elif changed && not clearOk then 4
    elif changed || level <> prevLevel then 1
    elif stablePassed then 2
    else 0

let private xhciEp0MaxPacket (spd: int) =
    if spd = XSPEED_LOW then 8
    elif spd = XSPEED_FULL then 8
    elif spd = XSPEED_HIGH then 64
    elif spd = XSPEED_SUPER then 512
    else 64

let private xhciDciFromAddr (addr: int) : int =
    (addr &&& 15) * 2 + ((addr >>> 7) &&& 1)

let private xhciDescStepValid (pos: int) (len: int) (cfgLen: int) : bool =
    pos >= 0 && len >= 2 && cfgLen >= 0 && pos <= cfgLen && len <= cfgLen - pos

let private xhciEpDescValid (dci: int) (xferType: int) (packet: int) (addMask: int) (occupied: bool) (dropping: bool) : bool =
    if dci < 2 || dci > 31 || xferType <= 0 || xferType > 3 || (packet <= 0 && xferType <> 1) then false
    else
        let flag = 1 <<< dci
        (addMask &&& flag) = 0 && (not occupied || dropping)

let private xhciSsEpCompValid (burst: int) (mult: int) (periodic: bool) (esit: int) (packet: int) : bool =
    burst >= 0 && burst <= 15 && mult >= 0 && mult <= 2 &&
    (not periodic || (packet > 0 && esit > 0 && esit <= packet * (burst + 1) * (mult + 1)))

let private xhciFsEp0PacketValid (packet: int) : bool =
    packet = 8 || packet = 16 || packet = 32 || packet = 64

let private xhciHubDescValid (descType: int) (ports: int) (packet: int) (maxPorts: int) : bool =
    descType = USB_DESC_HUB && ports > 0 && ports <= maxPorts && packet >= ports / 8 + 1

let private xhciStringDescLenValid (len: int) (descType: int) (minLen: int) (maxLen: int) : bool =
    descType = 3 && len >= minLen && len <= maxLen && (len &&& 1) = 0

let private usbMscCswValid (cswCc: int) (sigVal: int) (cswTag: int) (expectedTag: int) (status: int) (dataCc: int) (residue: int) : bool =
    cswCc = CC_SUCCESS && sigVal = CSW_SIG && cswTag = expectedTag && status >= 0 && status <= 1 &&
    (status <> 0 || (dataCc = CC_SUCCESS && residue = 0))

let private xhciMscCapacityValid (lastLba: int64) (blockSize: int) : bool =
    lastLba >= 0L && lastLba < 4294967295L && blockSize >= 512 && blockSize <= 65536 && blockSize % 512 = 0

let private xhciHidItemLen (prefix: int) (pos: int) (length: int) : int =
    let bytes = prefix &&& 3
    if prefix = 0xFE || bytes = 3 || pos < 0 || length < 0 || pos >= length || bytes > length - pos - 1 then -1
    else bytes

let private xhciHidSignExtend (value: int) (bytes: int) : int =
    if bytes > 0 && bytes <= 2 && value >= (1 <<< (8 * bytes - 1)) then value - (1 <<< (8 * bytes))
    else value

let private xhciHidInputValid (depth: int) (width: int) (count: int) (bits: int) (packet: int) : bool =
    depth > 0 && width > 0 && width <= 16 && count > 0 && packet > 0 && packet <= 0x0FFFFFFF &&
    bits >= 0 && bits <= 8 * packet && count <= (8 * packet - bits) / width

let private xhciHidUsageAt (i: int) (locals: int) (usageAtI: int) (usageLast: int) (usageMin: int) (usageMax: int) : int =
    if i < locals then usageAtI
    elif i >= 0 && usageMin >= 0 && usageMax >= usageMin then
        if i >= usageMax - usageMin then usageMax else usageMin + i
    elif locals > 0 then usageLast
    else -1

let private xhciHidFieldIndex (page: int) (inputFlags: int) (low: int) (high: int) (width: int) (usage: int) : int =
    if page = 1 && (inputFlags &&& 4) = 0 && high > low && (usage = 0x30 || usage = 0x31) then usage - 0x30
    elif page = 1 && (inputFlags &&& 4) <> 0 && usage = 0x38 && low < 0 then 2
    elif page = 9 && width = 1 && usage >= 1 && usage <= 5 then usage + 2
    else -1

let private xhciHidReportIdValid (bits: int) (value: int) : bool =
    bits = 0 && value > 0 && value <= 255

// ---- Verbatim pure helpers from drivers/usb/bt_usb.fs ----
let private btHciEventLen (paramLen: int) : int =
    if paramLen < 0 || paramLen > 255 then -1 else 2 + paramLen

let private btHciCmdLenValid (paramLen: int) (maxCmdBytes: int) : bool =
    paramLen >= 0 && paramLen <= 255 && 3 + paramLen <= maxCmdBytes

let private btHciCmdReplyValid (code: int) (n: int) : bool =
    if code = 0x0E then n >= 5 && n <= 257
    elif code = 0x0F then n = 6
    else true

let private btAclFrameLen (aclLen: int) (maxBytes: int) : int =
    if aclLen < 0 then -1
    else
        let total = 4 + aclLen
        if total > maxBytes then -1 else total

let private btAclHandleMatch (rawHandle: int) (expected: int) : bool =
    expected <> 0 && (rawHandle &&& 0xDFFF) = (expected &&& 0xFFF)

let private btL2capFrameValid (totalLen: int) (l2capLen: int) : bool =
    totalLen >= 8 && l2capLen >= 0 && l2capLen = totalLen - 8

let private btL2capSigAdvance (pos: int) (sigLen: int) (totalLen: int) : int =
    if pos < 8 || sigLen < 0 || pos + 4 > totalLen then -1
    elif sigLen > totalLen - (pos + 4) then -1
    else pos + 4 + sigLen

let private btVoiceFrameValid (payloadLen: int) (maxVoiceBytes: int) : bool =
    payloadLen >= 0 && payloadLen <= maxVoiceBytes

let private btIntelTlvAdvance (pos: int) (size: int) (total: int) : int =
    if pos < 1 || size < 0 || total < 2 || pos > total - 2 then -1
    elif size > total - (pos + 2) then -1
    else pos + 2 + size

let private btIntelVersionResult (valid: bool) (pos: int) (total: int) (cnvi: int) (cnvr: int) (mode: int) (secure: int) : int =
    if not valid || pos <> total then USB_EPROTO
    elif (cnvi &&& 0x0FFF) <> 0x0400 || (cnvr &&& 0x0FFF) <> 0x0410 then -95
    elif mode = 3 || (mode = 1 && secure = 0) then mode
    else -95

let private btIntelImageHeaderValid (size: int) (rsaType: int) (ecdsaVer: int) (ecdsaType: int) : bool =
    size > 964 && rsaType = 0x00010000 && ecdsaVer = 6 && ecdsaType = 0x00020000

let private btIntelImageCmdLen (pos: int) (head: int) (paramLen: int) (size: int) : int =
    if pos < 964 || head < 964 || head > pos || pos >= size || size - pos < 3 then -1
    elif paramLen < 0 || paramLen > 255 then -1
    else
        let len = 3 + paramLen
        if len > size - pos || pos - head > 252 - len then -1
        else len

let private btIntelDdcEntryLen (lenByte: int) (pos: int) (size: int) : int =
    if pos < 0 || pos >= size || lenByte < 0 || lenByte > 255 then -1
    else
        let n = 1 + lenByte
        if n < 3 || n > 255 || n > size - pos then -1
        else n

let private btMtkWmtExpectedLen (op: int) : int =
    if op = 6 then 9 else 7

let private btMtkWmtReplyStatus (op: int) (n: int) (evt: int) (evtLen: int) (wmtFlag: int) (wmtOp: int) (wmtLen: int) (b6: int) (b7: int) (b8: int) : int =
    let expected = btMtkWmtExpectedLen op
    if n = 0 then USB_ETIMEDOUT
    elif n < 0 then n
    elif n <> expected || evt <> 0xE4 || wmtFlag <> 2 || wmtOp <> op || evtLen <> n - 2 || wmtLen <> n - 6 then USB_EPROTO
    elif op = 6 then
        if b7 = 4 && b8 = 4 then 0 else USB_EPROTO
    else b6

let private btMtkImageSectionsValid (size: int) (sections: int) : bool =
    size >= 96 && sections > 0 && sections <= (size - 96) / 64

let private btMtkImageSectionValid (size: int) (sections: int) (off: int) (count: int) : bool =
    if not (btMtkImageSectionsValid size sections) || count < 0 then false
    elif count = 0 then true
    else
        let dataStart = 96 + sections * 64
        off >= dataStart && off <= size && count <= size - off

let private btMtkImageChunkFlag (pos: int) (chunkLen: int) (count: int) : int =
    if pos = 0 then 1
    elif chunkLen = count - pos then 3
    else 2

// ---- Test harness ----
let mutable private passed = 0
let mutable private failed = 0

let private check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let private normalizeLines (s: string) =
    s.Replace("\r\n", "\n").Split('\n') |> Array.map (fun l -> l.TrimEnd())

let private containsBlock (fileRel: string) (block: string) =
    let text = File.ReadAllText(Path.Combine(repoRoot, fileRel)).Replace("\r\n", "\n")
    text.Contains(block.Replace("\r\n", "\n"))

// Verify verbatim source match against drivers/storage/sdhci.fs and drivers/audio/hda.fs.
check "source sync: sdClockEncode" (containsBlock "drivers/storage/sdhci.fs" """let sdClockEncode (version: int) (baseKhz: int) (targetKhz: int) : int =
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
            ((half &&& 255) <<< 8) ||| ((half >>> 8) <<< 6) ||| 1""")

check "source sync: sdWaitState" (containsBlock "drivers/storage/sdhci.fs" """let sdWaitState (status: int) (event: int) : int =
    if isOnes32 status then -1
    else
        let bits = status &&& (event ||| 0x8080)
        if bits = 0 then 0
        elif bits = event then 1
        else -1""")

check "source sync: sdOcrReady" (containsBlock "drivers/storage/sdhci.fs" """let sdOcrReady (ocr: int) (window: int) : bool =
    not (isOnes32 ocr) && ocr &&& 0x80000000 <> 0 && ocr &&& window <> 0""")

check "source sync: sdReadRetryable" (containsBlock "drivers/storage/sdhci.fs" """let sdReadRetryable (status: int) : bool =
    not (isOnes32 status) && status &&& 0x00770000 <> 0 && status &&& 0xFF880080 = 0""")

let sdhciText = File.ReadAllText(Path.Combine(repoRoot, "drivers/storage/sdhci.fs")).Replace("\r\n", "\n")
check "sdPowerUp guards R1 and OCR disconnect" (
    sdhciText.Contains("not (isOnes32 r1) && r1 &&& 0x20 <> 0") &&
    sdhciText.Contains("if isOnes32 raw then ok <- false") &&
    sdhciText.Contains("if ok && sdOcrReady ocr window then ocr else 0"))

check "source sync: sdParseCsd" (containsBlock "drivers/storage/sdhci.fs" """let sdParseCsd (r3: int) (r2: int) (r1: int) (r0: int) (highCapacity: bool) : int64 =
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
        else 0L""")

check "source sync: sdCsdWritable" (containsBlock "drivers/storage/sdhci.fs" """let sdCsdWritable (r2: int) (r0: int) : bool =
    not (isOnes32 r2) && not (isOnes32 r0) &&
    r2 &&& 0x10000 <> 0 && (r0 >>> 14) &&& 15 = 9 && r0 &&& 0x30 = 0""")

check "source sync: sdParseCid" (containsBlock "drivers/storage/sdhci.fs" """let sdParseCid (r3: int) (r2: int) (r1: int) (r0: int) (mmc: bool) : struct (int * int * int) =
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
        struct (mid, oid, psn)""")

check "source sync: hdaCorbNext" (containsBlock "drivers/audio/hda.fs" """let hdaCorbNext (wpos: int) : int =
    (wpos + 1) &&& 0xFF""")

check "source sync: hdaRirbNext" (containsBlock "drivers/audio/hda.fs" """let hdaRirbNext (rawWp: int) (rpos: int) : int =
    if isOnes32 rawWp || rawWp = 0xFFFF then -2
    else
        let wp = rawWp &&& 0xFF
        let rp = rpos &&& 0xFF
        if wp = rp then -1 else (rp + 1) &&& 0xFF""")

check "source sync: hdaRirbStsClear" (containsBlock "drivers/audio/hda.fs" """let hdaRirbStsClear (sts: int) : int =
    if isOnes32 sts || sts = 0xFF then 0 else sts &&& 5""")

check "source sync: hdaRingDelta" (containsBlock "drivers/audio/hda.fs" """let hdaRingDelta (cur: int) (prev: int) (size: int) : int =
    if size <= 0 || isOnes32 cur || isOnes32 prev then -1
    elif cur < 0 || cur >= size || prev < 0 || prev >= size then -1
    else (cur - prev + size) % size""")

let hdaText = File.ReadAllText(Path.Combine(repoRoot, "drivers/audio/hda.fs")).Replace("\r\n", "\n")
check "hda.fs guards GCTL, RIRBSTS, and LPIB disconnect" (
    hdaText.Contains("if a = 0 || isOnes32 gctl1 then 0") &&
    hdaText.Contains("let next = hdaRirbNext (hdaR16 d hdaRirbWp) d.RirbRpos") &&
    hdaText.Contains("let rsts = hdaRirbStsClear (regRd8 d.Bar hdaRirbSts)") &&
    hdaText.Contains("let delta = hdaRingDelta pos (tg d (568 + s)) stRingBytes") &&
    hdaText.Contains("let delay = hdaRingDelta pos lpib stRingBytes") &&
    hdaText.Contains("if fifo < 0 || fifo > stRingBytes / 2"))

check "source sync: hdaDecodeConnections" (containsBlock "drivers/audio/hda.fs" """let hdaDecodeConnections (dest: int[]) count (word: int) bits entries =
    if entries = 0 then count
    elif (bits <> 8 && bits <> 16) || count < 0 || count >= dest.Length || entries < 0 || entries > 32 / bits then -1
    else
        let mask = (1 <<< (bits - 1)) - 1
        let mutable n = count
        let mutable i = 0
        while i < entries && n >= 0 do
            let raw = word >>> (i * bits)
            let last = raw &&& mask
            let range = raw &&& (mask + 1) <> 0
            let first = if not range then last elif n = 0 then 0 else dest.[n - 1] + 1
            if first = 0 || first > last || last - first >= dest.Length - n then n <- -1
            else
                for v = first to last do
                    dest.[n] <- v
                    n <- n + 1
            i <- i + 1
        n""")

check "source sync: hdaPowerStateMatch" (containsBlock "drivers/audio/hda.fs" """let hdaPowerStateMatch (raw: int) (target: int) : int =
    if raw = -1 || (raw &&& 0x100) <> 0 || (target = 0 && (raw &&& 0x400) <> 0) then -1
    elif ((raw >>> 4) &&& 0xF) = (target &&& 0xF) then 1
    else 0""")

check "source sync: hdaPickHeadsetMic" (containsBlock "drivers/audio/hda.fs" """let hdaPickHeadsetMic (dev: int) (conn: int) (caps: int) : int =
    if (caps &&& 0x200) <> 0 || conn = 1 then 0
    elif dev = 0xA && conn = 2 then 3   // fixed internal mic
    elif dev = 0xA then 2               // external / combo headset mic jack
    elif dev = 8 then 1                 // line-in fallback
    else 0""")

// ---- sdParseCsd edge cases ----
let csdV2R3 = 1 <<< 22
let csdV2R2 = 0x4000 ||| (9 <<< 8) // CCC bit 2 + READ_BL_LEN = 9
check "sdParseCsd: all-ones returns 0" (sdParseCsd -1 -1 -1 -1 true = 0L && sdParseCsd -1 -1 -1 -1 false = 0L)
check "sdParseCsd: all-zeros returns 0" (sdParseCsd 0 0 0 0 true = 0L && sdParseCsd 0 0 0 0 false = 0L)
check "sdParseCsd: missing CCC bit 2 returns 0" (sdParseCsd csdV2R3 (9 <<< 8) 0 0 true = 0L)
check "sdParseCsd: v2 min capacity (C_SIZE=0 -> 1024 blocks)" (sdParseCsd csdV2R3 csdV2R2 0 0 true = 1024L)
check "sdParseCsd: v2 512 MiB (C_SIZE=1023)" (sdParseCsd csdV2R3 csdV2R2 (1023 <<< 8) 0 true = 1048576L)
check "sdParseCsd: v2 max 22-bit C_SIZE" (sdParseCsd csdV2R3 csdV2R2 (0x3FFFFF <<< 8) 0 true = 4294967296L)
check "sdParseCsd: v2 wrong READ_BL_LEN rejected" (sdParseCsd csdV2R3 (0x4000 ||| (10 <<< 8)) 0 0 true = 0L)
check "sdParseCsd: v2 rejected when highCapacity=false" (sdParseCsd csdV2R3 csdV2R2 (1023 <<< 8) 0 false = 0L)
check "sdParseCsd: v1 min (READ_BL_LEN=9, MULT=0, C_SIZE=0 -> 4 blocks)" (sdParseCsd 0 (0x4000 ||| (9 <<< 8)) 0 0 false = 4L)
check "sdParseCsd: v1 split C_SIZE max (4095) with READ_BL_LEN=10 MULT=3" (
    sdParseCsd 0 (0x4000 ||| (10 <<< 8) ||| 3) ((0x3FF <<< 22) ||| (3 <<< 7)) 0 false = (4096L <<< 6))
check "sdParseCsd: v1 READ_BL_LEN=11 allowed" (sdParseCsd 0 (0x4000 ||| (11 <<< 8)) 0 0 false = 16L)
check "sdParseCsd: v1 READ_BL_LEN=12 rejected" (sdParseCsd 0 (0x4000 ||| (12 <<< 8)) 0 0 false = 0L)
check "sdParseCsd: v1 READ_BL_LEN=8 rejected" (sdParseCsd 0 (0x4000 ||| (8 <<< 8)) 0 0 false = 0L)
check "sdParseCsd: v1 rejected when highCapacity=true" (sdParseCsd 0 (0x4000 ||| (9 <<< 8)) 0 0 true = 0L)
check "sdParseCsd: unsupported format 2/3 rejected" (
    sdParseCsd (2 <<< 22) csdV2R2 0 0 true = 0L && sdParseCsd (3 <<< 22) csdV2R2 0 0 false = 0L)

// ---- sdCsdWritable edge cases ----
let wrR2 = 0x10000
let wrR0 = 9 <<< 14
check "sdCsdWritable: valid writable" (sdCsdWritable wrR2 wrR0)
check "sdCsdWritable: all-ones rejected" (not (sdCsdWritable -1 wrR0) && not (sdCsdWritable wrR2 -1))
check "sdCsdWritable: missing CCC bit 4 rejected" (not (sdCsdWritable 0 wrR0))
check "sdCsdWritable: WRITE_BL_LEN 8 or 10 rejected" (not (sdCsdWritable wrR2 (8 <<< 14)) && not (sdCsdWritable wrR2 (10 <<< 14)))
check "sdCsdWritable: TMP_WRITE_PROTECT rejected" (not (sdCsdWritable wrR2 (wrR0 ||| 0x10)))
check "sdCsdWritable: PERM_WRITE_PROTECT rejected" (not (sdCsdWritable wrR2 (wrR0 ||| 0x20)))
check "sdCsdWritable: both WP bits rejected" (not (sdCsdWritable wrR2 (wrR0 ||| 0x30)))

// ---- sdParseCid edge cases ----
check "sdParseCid: all-ones SD and eMMC return (0,0,0)" (
    sdParseCid -1 -1 -1 -1 false = struct (0, 0, 0) &&
    sdParseCid -1 -1 -1 -1 true = struct (0, 0, 0))
check "sdParseCid: SD extracts MID, 16-bit OID, split 32-bit PSN" (
    let r3 = (0xAB <<< 16) ||| 0x5344
    let r1 = (0x7FFF <<< 16) ||| 0x1234
    let r0 = (0x5678 <<< 16) ||| 0x00FF
    sdParseCid r3 0 r1 r0 false = struct (0xAB, 0x5344, 0x12345678))
check "sdParseCid: eMMC extracts MID, 8-bit OID, split 32-bit PSN" (
    let r3 = (0xCD <<< 16) ||| 0xFF42
    let r1 = (0x7FFF <<< 8) ||| 0x12
    let r0 = (0x345678 <<< 8) ||| 0xAB
    sdParseCid r3 0 r1 r0 true = struct (0xCD, 0x42, 0x12345678))

// ---- hdaPowerStateMatch edge cases ----
check "hdaPowerStateMatch: -1 returns -1" (hdaPowerStateMatch -1 0 = -1 && hdaPowerStateMatch -1 3 = -1)
check "hdaPowerStateMatch: PS-Error returns -1 even if PS-Act matches" (hdaPowerStateMatch 0x100 0 = -1 && hdaPowerStateMatch 0x133 3 = -1)
check "hdaPowerStateMatch: PS-SettingsReset fatal on D0" (hdaPowerStateMatch 0x400 0 = -1 && hdaPowerStateMatch 0x403 0 = -1)
check "hdaPowerStateMatch: PS-SettingsReset allowed on D3 match" (hdaPowerStateMatch 0x430 3 = 1)
check "hdaPowerStateMatch: D0/D1/D3 match returns 1" (
    hdaPowerStateMatch 0x00 0 = 1 && hdaPowerStateMatch 0x11 1 = 1 && hdaPowerStateMatch 0x33 3 = 1)
check "hdaPowerStateMatch: mismatch returns 0 (pending)" (
    hdaPowerStateMatch 0x30 0 = 0 && hdaPowerStateMatch 0x03 3 = 0)
check "hdaPowerStateMatch: target masked to 4 bits" (hdaPowerStateMatch 0x30 0x13 = 1)

// ---- hdaPickHeadsetMic edge cases ----
check "hdaPickHeadsetMic: digital pin rejected" (
    hdaPickHeadsetMic 0xA 2 0x200 = 0 && hdaPickHeadsetMic 0xA 0 0x200 = 0 && hdaPickHeadsetMic 8 0 0x200 = 0)
check "hdaPickHeadsetMic: unconnected pin rejected" (hdaPickHeadsetMic 0xA 1 0 = 0 && hdaPickHeadsetMic 8 1 0 = 0)
check "hdaPickHeadsetMic: fixed internal mic rank 3" (hdaPickHeadsetMic 0xA 2 0 = 3)
check "hdaPickHeadsetMic: external/combo mic jack rank 2" (hdaPickHeadsetMic 0xA 0 0 = 2 && hdaPickHeadsetMic 0xA 3 0 = 2)
check "hdaPickHeadsetMic: line-in fallback rank 1" (hdaPickHeadsetMic 8 0 0 = 1 && hdaPickHeadsetMic 8 2 0 = 1)
check "hdaPickHeadsetMic: non-capture devs rank 0" (
    hdaPickHeadsetMic 0 0 0 = 0 && hdaPickHeadsetMic 1 2 0 = 0 && hdaPickHeadsetMic 2 0 0 = 0)

// ---- hdaDecodeConnections edge cases ----
let buf4 = Array.zeroCreate<int> 4
let buf6 = Array.zeroCreate<int> 6
check "hdaDecodeConnections: entries=0 leaves count" (hdaDecodeConnections buf4 2 0x1234 8 0 = 2)
check "hdaDecodeConnections: invalid bits rejected" (
    hdaDecodeConnections buf4 0 1 4 1 = -1 && hdaDecodeConnections buf4 0 1 32 1 = -1 && hdaDecodeConnections buf4 0 1 0 1 = -1)
check "hdaDecodeConnections: invalid count/entries rejected" (
    hdaDecodeConnections buf4 -1 1 8 1 = -1 &&
    hdaDecodeConnections buf4 4 1 8 1 = -1 &&
    hdaDecodeConnections buf4 0 1 8 -1 = -1 &&
    hdaDecodeConnections buf4 0 1 8 5 = -1 &&
    hdaDecodeConnections buf4 0 1 16 3 = -1)
check "hdaDecodeConnections: 8-bit single entries" (
    let n = hdaDecodeConnections buf4 0 0x040302 8 3
    n = 3 && buf4.[0..2] = [| 2; 3; 4 |])
check "hdaDecodeConnections: 8-bit range exact fit" (
    let n = hdaDecodeConnections buf4 0 0x8502 8 2
    n = 4 && buf4.[0..3] = [| 2; 3; 4; 5 |])
check "hdaDecodeConnections: 8-bit range overflow rejected" (hdaDecodeConnections buf4 0 0x8602 8 2 = -1)
check "hdaDecodeConnections: 8-bit leading range rejected" (hdaDecodeConnections buf4 0 0x85 8 1 = -1)
check "hdaDecodeConnections: 8-bit decreasing range rejected" (hdaDecodeConnections buf4 0 0x8205 8 2 = -1)
check "hdaDecodeConnections: 8-bit zero node ID rejected" (hdaDecodeConnections buf4 0 0x00 8 1 = -1)
check "hdaDecodeConnections: 16-bit single + range" (
    let n = hdaDecodeConnections buf6 0 0x80040002 16 2
    n = 3 && buf6.[0..2] = [| 2; 3; 4 |])
check "hdaDecodeConnections: 16-bit zero node ID rejected" (hdaDecodeConnections buf6 0 0x0000 16 1 = -1)

// ---- Source sync for os/vtd.fs, os/amdvi.fs, os/iommu.fs ----
check "source sync: vtdQiHasSpace" (containsBlock "os/vtd.fs" """let vtdQiHasSpace (head: int64) (tail: int) : bool =
    head >= 0L && head < 4096L && (head &&& 15L) = 0L &&
    tail >= 0 && tail < 4096 && (tail &&& 15) = 0 &&
    (let h = int head
     let next = (tail + 16) &&& 4095
     let finish = (next + 16) &&& 4095
     next <> h && finish <> h)""")

check "source sync: vtdFstsQiOk" (containsBlock "os/vtd.fs" """let vtdFstsQiOk (fsts: int) : bool =
    not (isOnes32 fsts) && (fsts &&& 0x70) = 0""")

check "source sync: vtdGstsQiEnabled" (containsBlock "os/vtd.fs" """let vtdGstsQiEnabled (gsts: int) : bool =
    not (isOnes32 gsts) && (gsts &&& 0x04000000) <> 0""")

check "source sync: amdViStatusOk" (containsBlock "os/amdvi.fs" """let amdViStatusOk (status: int64) : bool =
    status <> -1L && (status &&& 0x19L) = 0x18L""")

check "source sync: amdViCmdHasSpace" (containsBlock "os/amdvi.fs" """let amdViCmdHasSpace (headBytes: int64) (nextIdx: int) (pending: int) (count: int) : bool =
    headBytes >= 0L && headBytes < 4096L && (headBytes &&& 15L) = 0L &&
    nextIdx >= 0 && nextIdx < 256 &&
    pending >= 0 && count > 0 && pending + count < 256 &&
    (let headIdx = int (headBytes >>> 4)
     let mutable ok = true
     let mutable k = 1
     while k <= count && ok do
         if ((nextIdx + k) &&& 255) = headIdx then ok <- false
         k <- k + 1
     ok)""")

let iommuText = File.ReadAllText(Path.Combine(repoRoot, "os/iommu.fs")).Replace("\r\n", "\n")
check "iommu single source of truth: no duplicate VtdIrState/AmdViIrState overlays" (
    not (iommuText.Contains("VtdIrState")) &&
    not (iommuText.Contains("AmdViIrState")) &&
    iommuText.Contains("vtdInterruptStop unit") &&
    iommuText.Contains("amdViInterruptStop unit (ioDomainBdf k)"))

check "iommu IR fault symmetry: ioInterruptFaultPending and ioInterruptDenied dispatch AMD-Vi vs VT-d" (
    iommuText.Contains("if kRd32 k ioIsAmd <> 0 then amdViIrFaultPending unit\n    else vtdIrFaultPending unit") &&
    iommuText.Contains("if kRd32 k ioIsAmd <> 0 then amdViCheckIrDenied unit b\n    else vtdCheckIrDenied unit b"))

check "source sync: vtdFstsPpf" (containsBlock "os/vtd.fs" """let vtdFstsPpf (fsts: int) : bool =
    not (isOnes32 fsts) && (fsts &&& 2) <> 0""")

check "source sync: vtdIrFaultMatch" (containsBlock "os/vtd.fs" """let vtdIrFaultMatch (fsts: int) (low: int64) (hi: int64) (rid: int) : bool =
    not (isOnes32 fsts) && low <> -1L && hi <> -1L &&
    (fsts &&& 3) = 2 && low = (1L <<< 48) &&
    (hi &&& 65535L) = int64 rid &&
    ((hi >>> 32) &&& 255L) = 0x26L &&
    (hi &&& (1L <<< 63)) <> 0L""")

check "source sync: amdViEventOffsetValid" (containsBlock "os/amdvi.fs" """let amdViEventOffsetValid (off: int64) : bool =
    off >= 0L && off < 32768L && (off &&& 15L) = 0L""")

check "source sync: amdViEventIsIrFault" (containsBlock "os/amdvi.fs" """let amdViEventIsIrFault (word: int64) : bool =
    word <> -1L && ((word >>> 60) &&& 15L) = 8L""")

check "source sync: amdViIrFaultMatch" (containsBlock "os/amdvi.fs" """let amdViIrFaultMatch (word: int64) (rid: int) : bool =
    amdViEventIsIrFault word && int (word &&& 0xFFFFL) = rid""")

// ---- Source sync for drivers/storage/nvme.fs ----
check "source sync: nvmeNextIdx" (containsBlock "drivers/storage/nvme.fs" """let nvmeNextIdx (idx: int) (depth: int) : int =
    if depth <= 0 || idx < 0 || idx + 1 >= depth then 0 else idx + 1""")

check "source sync: nvmeNextCq" (containsBlock "drivers/storage/nvme.fs" """let nvmeNextCq (head: int) (phase: int) (depth: int) : struct (int * int) =
    if depth <= 0 || head < 0 then struct (0, phase &&& 1)
    elif head + 1 >= depth then struct (0, (phase &&& 1) ^^^ 1)
    else struct (head + 1, phase &&& 1)""")

check "source sync: nvmeCstsState" (containsBlock "drivers/storage/nvme.fs" """let nvmeCstsState (st: int) (want: int) : int =
    if isOnes32 st then -1
    elif (st &&& 1) = (want &&& 1) then 1
    else 0""")

check "source sync: nvmeCstsFatal" (containsBlock "drivers/storage/nvme.fs" """let nvmeCstsFatal (st: int) : bool =
    isOnes32 st || (st &&& 2) <> 0""")

check "source sync: nvmeCcDisableAction" (containsBlock "drivers/storage/nvme.fs" """let nvmeCcDisableAction (cc: int) : int =
    if isOnes32 cc then -1
    elif (cc &&& 1) <> 0 then 1
    else 0""")

check "source sync: nvmePrpPlan" (containsBlock "drivers/storage/nvme.fs" """let nvmePrpPlan (addr: int64) (bytes: int) : struct (int * int) =
    if (addr &&& 3L) <> 0L || bytes <= 0 then struct (0, 0)
    else
        let first = 4096 - int (addr &&& 4095L)
        if bytes <= first then struct (first, 0)
        elif bytes <= first + 4096 then struct (first, -1)
        else
            let pages = (bytes - first - 1) / 4096 + 1
            if pages > 512 then struct (0, 0)
            else struct (first, pages)""")

// ---- Source sync for drivers/storage/ahci.fs ----
check "source sync: ahciSlotValid" (containsBlock "drivers/storage/ahci.fs" """let ahciSlotValid (slot: int) (ncs: int) : bool =
    ncs >= 0 && ncs < 32 && slot >= 0 && slot <= ncs""")

check "source sync: ahciPrdDbc" (containsBlock "drivers/storage/ahci.fs" """let ahciPrdDbc (bytes: int) : int =
    if bytes <= 0 || (bytes &&& 1) <> 0 || bytes > 0x400000 then -1
    else (bytes - 1) ||| (1 <<< 31)""")

check "source sync: ahciPrdOk" (containsBlock "drivers/storage/ahci.fs" """let ahciPrdOk (addr: int64) (bytes: int) (s64: bool) : bool =
    addr > 0L && (addr &&& 1L) = 0L &&
    bytes > 0 && (bytes &&& 1) = 0 && bytes <= 0x400000 &&
    (s64 || (addr <= 0x100000000L && int64 bytes <= 0x100000000L - addr))""")

check "source sync: ahciIoBoundsOk" (containsBlock "drivers/storage/ahci.fs" """let ahciIoBoundsOk (lba: int64) (count: int64) (blocks: int64) (maxSectors: int) : bool =
    maxSectors > 0 && count >= 1L && count <= int64 maxSectors &&
    lba >= 0L && blocks >= 0L && lba <= blocks && count <= blocks - lba""")

let ahciText = File.ReadAllText(Path.Combine(repoRoot, "drivers/storage/ahci.fs")).Replace("\r\n", "\n")
check "ahciPoll guards PxCI and PxTFD disconnect" (
    ahciText.Contains("let ci = portR ps 0x38<regoff>\n        if isOnes32 ci then 0x2FFFF") &&
    ahciText.Contains("if isOnes32 tfd || (tfd &&& 0x21) <> 0"))

check "ahciBuild checks dbc = -1 instead of signed dbc < 0" (
    ahciText.Contains("if dbc = -1 then") &&
    not (ahciText.Contains("if dbc < 0 then")))

let amdviText = File.ReadAllText(Path.Combine(repoRoot, "os/amdvi.fs")).Replace("\r\n", "\n")
let amdCheckStart = amdviText.IndexOf("let amdViCheckDenied ")
let amdCheckBody = if amdCheckStart >= 0 then amdviText.Substring(amdCheckStart) else ""
check "amdViCheckDenied guards transient disconnect and unlocks before panic" (
    amdCheckBody.Contains("if kIsNull s.Events || kIsNull s.Completion then false") &&
    amdCheckBody.Contains("if amdViEventOffsetValid headRaw && amdViEventOffsetValid tailRaw then") &&
    not (amdCheckBody.Contains("eventOffset regs")) &&
    amdCheckBody.Contains("elif status <> -1L then\n            stopped <- true") &&
    amdCheckBody.IndexOf("spinUnlockK lock") < amdCheckBody.IndexOf("if stopped then kernelPanic"))

// ---- Source sync for drivers/usb/xhci.fs ----
check "source sync: trbType/trbSlotId/trbCompCode" (containsBlock "drivers/usb/xhci.fs" """let trbType (ctrl: int) = (ctrl >>> 10) &&& 0x3F
let trbSlotId (ctrl: int) = (ctrl >>> 24) &&& 0xFF
let trbCompCode (st: int) = (st >>> 24) &&& 0xFF""")

check "source sync: xhciNextTrb" (containsBlock "drivers/usb/xhci.fs" """let xhciNextTrb (idx: int) (size: int) : struct (int * bool) =
    if size <= 1 || idx < 0 then struct (0, false)
    elif idx + 1 >= size - 1 then struct (0, true)
    else struct (idx + 1, false)""")

check "source sync: xhciNextEvt" (containsBlock "drivers/usb/xhci.fs" """let xhciNextEvt (idx: int) (cycle: int) (size: int) : struct (int * int) =
    if size <= 0 || idx < 0 then struct (0, cycle &&& 1)
    elif idx + 1 >= size then struct (0, (cycle &&& 1) ^^^ 1)
    else struct (idx + 1, cycle &&& 1)""")

check "source sync: xhciStatusFault" (containsBlock "drivers/usb/xhci.fs" """let xhciStatusFault (status: int) : bool =
    isOnes32 status || (status &&& 0x1004) <> 0""")

check "source sync: xhciPortIsLost" (containsBlock "drivers/usb/xhci.fs" """let xhciPortIsLost (status: int) (hasChild: bool) (failed: bool) : bool =
    hasChild && (isOnes32 status || (status &&& 1) = 0 || (status &&& (1 <<< 17)) <> 0 || (status &&& 2) = 0 || failed)""")

check "source sync: xhciPortResetAction" (containsBlock "drivers/usb/xhci.fs" """let xhciPortResetAction (ps: int) (boot: bool) (forceReset: bool) : int =
    if isOnes32 ps || (ps &&& ((1 <<< 17) ||| 1)) <> 1 then -1
    elif boot || forceReset || (ps &&& 2) = 0 || ((ps >>> 10) &&& 0xF) < 4 then
        if ((ps >>> 10) &&& 0xF) >= 4 then 2 else 1
    else 0""")

check "source sync: xhciPortResetPending" (containsBlock "drivers/usb/xhci.fs" """let xhciPortResetPending (ps: int) (resetChange: int) : bool =
    not (isOnes32 ps) && (ps &&& (resetChange ||| 1 ||| (1 <<< 17))) = 1""")

check "source sync: xhciPortReady" (containsBlock "drivers/usb/xhci.fs" """let xhciPortReady (ps: int) (resetChange: int) : bool =
    if isOnes32 ps then false
    else
        let ready = 2 ||| 1 ||| resetChange
        (ps &&& ((1 <<< 17) ||| ready)) = ready""")

check "source sync: xhciBoundary64k" (containsBlock "drivers/usb/xhci.fs" """let xhciBoundary64k (addr: int64) : int =
    65536 - int (addr &&& 0xFFFFL)""")

check "source sync: xhciBulkTrbCount" (containsBlock "drivers/usb/xhci.fs" """let xhciBulkTrbCount (addr: int64) (len: int) (zlp: bool) : int =
    if len <= 0 then (if zlp then 1 else 0)
    else
        let room = xhciBoundary64k addr
        let extra =
            if len <= room then 0
            else (len - room - 1) / 65536 + 1
        1 + extra + (if zlp then 1 else 0)""")

check "source sync: xhciBulkChunkLen" (containsBlock "drivers/usb/xhci.fs" """let xhciBulkChunkLen (addr: int64) (remaining: int) : int =
    if remaining <= 0 then 0
    else min remaining (xhciBoundary64k addr)""")

check "source sync: xhciTdSize" (containsBlock "drivers/usb/xhci.fs" """let xhciTdSize (totalLen: int) (posAfter: int) (maxPacket: int) (last: bool) : int =
    if last || maxPacket <= 0 || totalLen <= 0 then 0
    else
        let packets = (totalLen - 1) / maxPacket + 1
        let donePkts = if posAfter <= 0 then 0 else posAfter / maxPacket
        let rem = packets - donePkts
        if rem <= 0 then 0
        elif rem > 31 then 31
        else rem""")

let xhciText = File.ReadAllText(Path.Combine(repoRoot, "drivers/usb/xhci.fs")).Replace("\r\n", "\n")
check "xhciControlXfer guards TRB_STOP_EP and TRB_SET_TR_DEQUEUE disconnect" (
    xhciText.Contains("if cc = XHCI_CC_GONE then") &&
    xhciText.Contains("if stopped = XHCI_CC_GONE || xhciDisconnected hc then") &&
    xhciText.Contains("if reset = XHCI_CC_GONE || xhciDisconnected hc then") &&
    xhciText.Contains("controller disconnected during control stop") &&
    xhciText.Contains("controller disconnected during control dequeue update"))

check "usbMscBulk guards TRB_STOP_EP disconnect" (
    xhciText.Contains("controller disconnected during storage timeout cleanup") &&
    xhciText.Contains("controller disconnected during storage stop") &&
    xhciText.Contains("if stopped = XHCI_CC_GONE then") &&
    xhciText.Contains("if cc = XHCI_CC_GONE then USB_EGONE else -1"))

check "source sync: usbCcStatus" (containsBlock "drivers/usb/xhci.fs" """let usbCcStatus (cc: int) =
    if cc = CC_SUCCESS || cc = CC_SHORT_PACKET then 0
    elif cc = 6 then USB_ESTALL
    elif cc = 0 then USB_ETIMEDOUT
    elif cc = 7 || cc = 8 then USB_ENOSPC
    elif cc >= 26 && cc <= 28 then USB_ECANCELED
    else USB_EPROTO""")

// ---- vtdQiHasSpace edge cases ----
check "vtdQiHasSpace: empty ring at 0" (vtdQiHasSpace 0L 0)
check "vtdQiHasSpace: empty ring at 2048" (vtdQiHasSpace 2048L 2048)
check "vtdQiHasSpace: wrap 4080 -> 0 -> 16 allowed" (vtdQiHasSpace 4080L 4080 && vtdQiHasSpace 32L 4080)
check "vtdQiHasSpace: collision at next (+16) rejected" (not (vtdQiHasSpace 16L 0) && not (vtdQiHasSpace 0L 4080))
check "vtdQiHasSpace: collision at finish (+32) rejected" (not (vtdQiHasSpace 32L 0) && not (vtdQiHasSpace 16L 4080))
check "vtdQiHasSpace: disconnect (-1L) rejected" (not (vtdQiHasSpace -1L 0))
check "vtdQiHasSpace: out-of-range or unaligned head rejected" (
    not (vtdQiHasSpace 4096L 0) && not (vtdQiHasSpace 8L 0) && not (vtdQiHasSpace -16L 0))
check "vtdQiHasSpace: out-of-range or unaligned tail rejected" (
    not (vtdQiHasSpace 0L -16) && not (vtdQiHasSpace 0L 4096) && not (vtdQiHasSpace 0L 8))

// ---- vtdFstsQiOk edge cases ----
check "vtdFstsQiOk: zero ok" (vtdFstsQiOk 0)
check "vtdFstsQiOk: PFO/PPF allowed during QI" (vtdFstsQiOk 0x03 && vtdFstsQiOk 0x02)
check "vtdFstsQiOk: IQE/ICE/ITE rejected" (
    not (vtdFstsQiOk 0x10) && not (vtdFstsQiOk 0x20) && not (vtdFstsQiOk 0x40) && not (vtdFstsQiOk 0x70))
check "vtdFstsQiOk: all-ones disconnect rejected" (not (vtdFstsQiOk -1))

// ---- vtdGstsQiEnabled edge cases ----
check "vtdGstsQiEnabled: QIES set ok" (vtdGstsQiEnabled 0x04000000 && vtdGstsQiEnabled (0x80000000 ||| 0x04000000 ||| 0x02000000))
check "vtdGstsQiEnabled: QIES clear rejected" (not (vtdGstsQiEnabled 0) && not (vtdGstsQiEnabled 0x80000000))
check "vtdGstsQiEnabled: all-ones disconnect rejected" (not (vtdGstsQiEnabled -1))

// ---- amdViStatusOk edge cases ----
check "amdViStatusOk: cmd+event running ok" (amdViStatusOk 0x18L && amdViStatusOk 0x1EL)
check "amdViStatusOk: overflow bit 0 rejected" (not (amdViStatusOk 0x19L))
check "amdViStatusOk: stopped cmd or event ring rejected" (
    not (amdViStatusOk 0L) && not (amdViStatusOk 0x08L) && not (amdViStatusOk 0x10L))
check "amdViStatusOk: disconnect (-1L) rejected" (not (amdViStatusOk -1L))

// ---- amdViCmdHasSpace edge cases ----
check "amdViCmdHasSpace: empty ring allows 1 or 2" (
    amdViCmdHasSpace 0L 0 0 1 && amdViCmdHasSpace 0L 0 0 2)
check "amdViCmdHasSpace: 253 pending allows 2 (total 255)" (amdViCmdHasSpace 48L 0 253 2)
check "amdViCmdHasSpace: 254 pending rejects 2 (would wrap tail onto head)" (not (amdViCmdHasSpace 32L 0 254 2))
check "amdViCmdHasSpace: 254 pending allows 1 (waitCommands final slot)" (amdViCmdHasSpace 32L 0 254 1)
check "amdViCmdHasSpace: 255 pending rejects 1" (not (amdViCmdHasSpace 16L 0 255 1))
check "amdViCmdHasSpace: wrap around 255 -> 0 -> 1" (
    amdViCmdHasSpace (255L * 16L) 255 0 2 &&
    not (amdViCmdHasSpace 0L 255 0 2) &&
    not (amdViCmdHasSpace 16L 255 0 2))
check "amdViCmdHasSpace: disconnect (-1L) rejected" (not (amdViCmdHasSpace -1L 0 0 1))
check "amdViCmdHasSpace: unaligned/out-of-range head rejected" (
    not (amdViCmdHasSpace 8L 0 0 1) && not (amdViCmdHasSpace 4096L 0 0 1) && not (amdViCmdHasSpace -16L 0 0 1))
check "amdViCmdHasSpace: invalid next/pending/count rejected" (
    not (amdViCmdHasSpace 0L -1 0 1) &&
    not (amdViCmdHasSpace 0L 256 0 1) &&
    not (amdViCmdHasSpace 0L 0 -1 1) &&
    not (amdViCmdHasSpace 0L 0 0 0))

// ---- vtdFstsPpf & vtdIrFaultMatch edge cases ----
check "vtdFstsPpf: PPF set ok, PFO allowed" (vtdFstsPpf 2 && vtdFstsPpf 3)
check "vtdFstsPpf: PPF clear or disconnect rejected" (not (vtdFstsPpf 0) && not (vtdFstsPpf 1) && not (vtdFstsPpf -1))
let vtdGoodIrLo = 1L <<< 48
let vtdGoodIrHi = (1L <<< 63) ||| (0x26L <<< 32) ||| 0x0020L
check "vtdIrFaultMatch: valid IR fault matched" (vtdIrFaultMatch 2 vtdGoodIrLo vtdGoodIrHi 0x0020)
check "vtdIrFaultMatch: PFO set or PPF clear rejected" (
    not (vtdIrFaultMatch 3 vtdGoodIrLo vtdGoodIrHi 0x0020) &&
    not (vtdIrFaultMatch 0 vtdGoodIrLo vtdGoodIrHi 0x0020))
check "vtdIrFaultMatch: wrong RID, wrong reason, F=0, wrong low rejected" (
    not (vtdIrFaultMatch 2 vtdGoodIrLo vtdGoodIrHi 0x0021) &&
    not (vtdIrFaultMatch 2 vtdGoodIrLo ((1L <<< 63) ||| (0x25L <<< 32) ||| 0x0020L) 0x0020) &&
    not (vtdIrFaultMatch 2 vtdGoodIrLo ((0x26L <<< 32) ||| 0x0020L) 0x0020) &&
    not (vtdIrFaultMatch 2 0L vtdGoodIrHi 0x0020))
check "vtdIrFaultMatch: disconnects rejected" (
    not (vtdIrFaultMatch -1 vtdGoodIrLo vtdGoodIrHi 0x0020) &&
    not (vtdIrFaultMatch 2 -1L vtdGoodIrHi 0x0020) &&
    not (vtdIrFaultMatch 2 vtdGoodIrLo -1L 0x0020))

// ---- amdViEventOffsetValid, amdViEventIsIrFault, amdViIrFaultMatch edge cases ----
check "amdViEventOffsetValid: valid aligned offsets" (
    amdViEventOffsetValid 0L && amdViEventOffsetValid 16L && amdViEventOffsetValid 32752L)
check "amdViEventOffsetValid: invalid negative, out-of-range, unaligned, disconnect" (
    not (amdViEventOffsetValid -1L) &&
    not (amdViEventOffsetValid -16L) &&
    not (amdViEventOffsetValid 8L) &&
    not (amdViEventOffsetValid 32768L))
let amdGoodIrWord = (8L <<< 60) ||| 0x0028L
check "amdViEventIsIrFault: code 8 accepted, code 2/0/15/disconnect rejected" (
    amdViEventIsIrFault amdGoodIrWord &&
    not (amdViEventIsIrFault ((2L <<< 60) ||| 0x0028L)) &&
    not (amdViEventIsIrFault 0x0028L) &&
    not (amdViEventIsIrFault ((15L <<< 60) ||| 0x0028L)) &&
    not (amdViEventIsIrFault -1L))
check "amdViIrFaultMatch: requester match and mismatch" (
    amdViIrFaultMatch amdGoodIrWord 0x0028 &&
    not (amdViIrFaultMatch amdGoodIrWord 0x0029) &&
    not (amdViIrFaultMatch ((2L <<< 60) ||| 0x0028L) 0x0028) &&
    not (amdViIrFaultMatch -1L 0xFFFF))

// ---- NVMe pure helper edge cases ----
check "nvmeNextIdx: normal advance and wrap" (
    nvmeNextIdx 0 32 = 1 && nvmeNextIdx 30 32 = 31 && nvmeNextIdx 31 32 = 0 && nvmeNextIdx 63 64 = 0)
check "nvmeNextIdx: degenerate depth or negative/overshoot idx wraps to 0" (
    nvmeNextIdx 0 0 = 0 && nvmeNextIdx 0 -1 = 0 && nvmeNextIdx -5 32 = 0 && nvmeNextIdx 40 32 = 0)
check "nvmeNextCq: advance preserves phase, wrap toggles phase" (
    nvmeNextCq 0 1 32 = struct (1, 1) &&
    nvmeNextCq 30 1 32 = struct (31, 1) &&
    nvmeNextCq 31 1 32 = struct (0, 0) &&
    nvmeNextCq 31 0 32 = struct (0, 1))
check "nvmeNextCq: masks phase and handles degenerate depth/negative head" (
    nvmeNextCq 0 3 32 = struct (1, 1) &&
    nvmeNextCq 31 3 32 = struct (0, 0) &&
    nvmeNextCq -1 1 32 = struct (0, 1) &&
    nvmeNextCq 0 0 0 = struct (0, 0))
check "nvmeCstsState: match, wait, disconnect" (
    nvmeCstsState 0 0 = 1 &&
    nvmeCstsState 1 1 = 1 &&
    nvmeCstsState 0 1 = 0 &&
    nvmeCstsState 1 0 = 0 &&
    nvmeCstsState 2 0 = 1 &&
    nvmeCstsState -1 0 = -1 &&
    nvmeCstsState -1 1 = -1)
check "nvmeCstsFatal: CFS bit 1 and disconnect" (
    not (nvmeCstsFatal 0) && not (nvmeCstsFatal 1) && nvmeCstsFatal 2 && nvmeCstsFatal 3 && nvmeCstsFatal -1)
check "nvmeCcDisableAction: already disabled, needs clear, disconnect" (
    nvmeCcDisableAction 0 = 0 &&
    nvmeCcDisableAction 0x00460000 = 0 &&
    nvmeCcDisableAction 1 = 1 &&
    nvmeCcDisableAction 0x00460001 = 1 &&
    nvmeCcDisableAction -1 = -1)

check "nvmeNsFmtIndex: NVMe 1.4 ignores upper bits, NVMe 2.0 uses bits 6:5, bounds checked" (
    nvmeNsFmtIndex 0 0 = 0 &&
    nvmeNsFmtIndex 0x65 15 = 5 &&
    nvmeNsFmtIndex 0x25 22 = 21 &&
    nvmeNsFmtIndex 0x25 20 = -1 &&
    nvmeNsFmtIndex 0 64 = -1 &&
    nvmeNsFmtIndex 0 -1 = -1 &&
    nvmeNsFmtIndex 1 0 = -1)

check "nvmeLbafBlockSize: 512..4096 with MS=0 accepted, metadata/bad LBADS/disconnect rejected" (
    nvmeLbafBlockSize (9 <<< 16) = 512 &&
    nvmeLbafBlockSize (10 <<< 16) = 1024 &&
    nvmeLbafBlockSize (11 <<< 16) = 2048 &&
    nvmeLbafBlockSize (12 <<< 16) = 4096 &&
    nvmeLbafBlockSize (8 <<< 16) = 0 &&
    nvmeLbafBlockSize (13 <<< 16) = 0 &&
    nvmeLbafBlockSize ((9 <<< 16) ||| 8) = 0 &&
    nvmeLbafBlockSize -1 = 0)

check "nvmePrpPlan: alignment, non-positive bytes, PRP1-only, PRP1+PRP2, PRP list counts" (
    nvmePrpPlan 0x1001L 512 = struct (0, 0) &&
    nvmePrpPlan 0x1002L 512 = struct (0, 0) &&
    nvmePrpPlan 0x1003L 512 = struct (0, 0) &&
    nvmePrpPlan 0x1000L 0 = struct (0, 0) &&
    nvmePrpPlan 0x1000L -512 = struct (0, 0) &&
    nvmePrpPlan 0x1000L 512 = struct (4096, 0) &&
    nvmePrpPlan 0x1000L 4096 = struct (4096, 0) &&
    nvmePrpPlan 0x1000L 4097 = struct (4096, -1) &&
    nvmePrpPlan 0x1000L 8192 = struct (4096, -1) &&
    nvmePrpPlan 0x1000L 8193 = struct (4096, 2) &&
    nvmePrpPlan 0x1F00L 256 = struct (256, 0) &&
    nvmePrpPlan 0x1F00L 257 = struct (256, -1) &&
    nvmePrpPlan 0x1F00L 4352 = struct (256, -1) &&
    nvmePrpPlan 0x1F00L 4353 = struct (256, 2) &&
    nvmePrpPlan 0x1000L 131072 = struct (4096, 31) &&
    nvmePrpPlan 0x1FFCL 131072 = struct (4, 32) &&
    nvmePrpPlan 0x1000L (513 * 4096) = struct (4096, 512) &&
    nvmePrpPlan 0x1000L (514 * 4096) = struct (0, 0) &&
    nvmePrpPlan 0x1000L Int32.MaxValue = struct (0, 0))

// ---- AHCI pure helper edge cases ----
check "ahciSlotValid: bounds slot against NCS 0..31" (
    ahciSlotValid 0 0 &&
    ahciSlotValid 0 31 &&
    ahciSlotValid 31 31 &&
    not (ahciSlotValid 1 0) &&
    not (ahciSlotValid -1 31) &&
    not (ahciSlotValid 32 31) &&
    not (ahciSlotValid 0 32) &&
    not (ahciSlotValid 0 -1))

check "ahciPrdDbc: even 1..4 MiB sets (bytes-1)|IOC, invalid returns -1" (
    ahciPrdDbc 512 = (511 ||| (1 <<< 31)) &&
    ahciPrdDbc 2 = (1 ||| (1 <<< 31)) &&
    ahciPrdDbc 0x400000 = (0x3FFFFF ||| (1 <<< 31)) &&
    ahciPrdDbc 512 <> -1 &&
    ahciPrdDbc 2 <> -1 &&
    ahciPrdDbc 0x400000 <> -1 &&
    ahciPrdDbc 0 = -1 &&
    ahciPrdDbc -512 = -1 &&
    ahciPrdDbc 511 = -1 &&
    ahciPrdDbc 0x400002 = -1)

check "ahciPrdOk: alignment, zero/negative addr, 4 GiB boundary on 32-bit HBA, 64-bit allowed" (
    ahciPrdOk 0x100000L 512 false &&
    ahciPrdOk 0xFFFFFE00L 512 false &&
    not (ahciPrdOk 0xFFFFFE00L 514 false) &&
    not (ahciPrdOk 0x100000000L 512 false) &&
    ahciPrdOk 0x100000000L 512 true &&
    ahciPrdOk 0x400000000L 131072 true &&
    not (ahciPrdOk 0L 512 true) &&
    not (ahciPrdOk -1L 512 true) &&
    not (ahciPrdOk 0x1001L 512 true) &&
    not (ahciPrdOk 0x1000L 511 true) &&
    not (ahciPrdOk 0x1000L 0 true) &&
    not (ahciPrdOk 0x1000L 0x400002 true))

check "ahciIoBoundsOk: exact boundary and overflow-safe rejection" (
    ahciIoBoundsOk 0L 1L 100L 256 &&
    ahciIoBoundsOk 99L 1L 100L 256 &&
    ahciIoBoundsOk 0L 256L 256L 256 &&
    not (ahciIoBoundsOk 100L 1L 100L 256) &&
    not (ahciIoBoundsOk 90L 11L 100L 256) &&
    not (ahciIoBoundsOk 0L 257L 1000L 256) &&
    not (ahciIoBoundsOk 0L 0L 100L 256) &&
    not (ahciIoBoundsOk -1L 1L 100L 256) &&
    not (ahciIoBoundsOk Int64.MaxValue 1L Int64.MaxValue 256) &&
    not (ahciIoBoundsOk 0L 1L 100L 0))

// ---- xHCI pure helper edge cases ----
check "trbType/trbSlotId/trbCompCode: extract unsigned fields including sign bit" (
    let ctrl = (0xA5 <<< 24) ||| (32 <<< 10) ||| 1
    trbType ctrl = 32 &&
    trbSlotId ctrl = 0xA5 &&
    trbCompCode (0x81 <<< 24) = 0x81 &&
    trbCompCode (1 <<< 24) = 1 &&
    trbCompCode -1 = 0xFF)
check "xhciNextTrb: advance, wrap at size - 2 leaving Link TRB slot size - 1" (
    xhciNextTrb 0 64 = struct (1, false) &&
    xhciNextTrb 61 64 = struct (62, false) &&
    xhciNextTrb 62 64 = struct (0, true) &&
    xhciNextTrb 63 64 = struct (0, true) &&
    xhciNextTrb 253 256 = struct (254, false) &&
    xhciNextTrb 254 256 = struct (0, true))
check "xhciNextTrb: degenerate size or negative index" (
    xhciNextTrb 0 0 = struct (0, false) &&
    xhciNextTrb 0 1 = struct (0, false) &&
    xhciNextTrb -1 64 = struct (0, false))
check "xhciNextEvt: advance preserves cycle, wrap flips cycle" (
    xhciNextEvt 0 1 256 = struct (1, 1) &&
    xhciNextEvt 254 1 256 = struct (255, 1) &&
    xhciNextEvt 255 1 256 = struct (0, 0) &&
    xhciNextEvt 255 0 256 = struct (0, 1) &&
    xhciNextEvt 0 0 0 = struct (0, 0) &&
    xhciNextEvt -1 1 256 = struct (0, 1))
check "xhciStatusFault: HSE/HCE/disconnect flagged, normal/HCH/EINT clean" (
    not (xhciStatusFault 0) &&
    not (xhciStatusFault 1) &&
    not (xhciStatusFault 8) &&
    xhciStatusFault 0x0004 &&
    xhciStatusFault 0x1000 &&
    xhciStatusFault 0x1004 &&
    xhciStatusFault -1)
check "usbCcStatus: maps completion codes accurately" (
    usbCcStatus 1 = 0 &&
    usbCcStatus 13 = 0 &&
    usbCcStatus 6 = USB_ESTALL &&
    usbCcStatus 0 = USB_ETIMEDOUT &&
    usbCcStatus 7 = USB_ENOSPC &&
    usbCcStatus 8 = USB_ENOSPC &&
    usbCcStatus 26 = USB_ECANCELED &&
    usbCcStatus 27 = USB_ECANCELED &&
    usbCcStatus 28 = USB_ECANCELED &&
    usbCcStatus 25 = USB_EPROTO &&
    usbCcStatus 29 = USB_EPROTO &&
    usbCcStatus 255 = USB_EPROTO &&
    usbCcStatus -1 = USB_EPROTO)

let private csc = 1 <<< 17
let private wrc = 1 <<< 19
let private prc = 1 <<< 21
check "xhciPortIsLost: disconnect, unconnect, CSC, PED=0, failed mark child lost" (
    not (xhciPortIsLost -1 false false) &&
    xhciPortIsLost -1 true false &&
    not (xhciPortIsLost 0x03 true false) &&
    xhciPortIsLost 0x02 true false &&
    xhciPortIsLost 0x01 true false &&
    xhciPortIsLost (0x03 ||| csc) true false &&
    xhciPortIsLost 0x03 true true &&
    not (xhciPortIsLost 0x00 false true))

check "xhciPortResetAction: disconnect/CSC/unconnected skip, SS warm reset vs USB2 PR" (
    xhciPortResetAction -1 true false = -1 &&
    xhciPortResetAction 0 true false = -1 &&
    xhciPortResetAction (1 ||| csc) false false = -1 &&
    xhciPortResetAction (0x03 ||| (4 <<< 10)) false false = 0 &&
    xhciPortResetAction (0x03 ||| (4 <<< 10)) false true = 2 &&
    xhciPortResetAction (0x03 ||| (4 <<< 10)) true false = 2 &&
    xhciPortResetAction (0x01 ||| (4 <<< 10)) false false = 2 &&
    xhciPortResetAction (0x03 ||| (3 <<< 10)) false false = 1 &&
    xhciPortResetAction (0x01 ||| (1 <<< 10)) false false = 1)

check "xhciPortResetPending: exits on PRC/WRC, CSC, disconnect, or CCS drop" (
    xhciPortResetPending 1 prc &&
    xhciPortResetPending 1 wrc &&
    not (xhciPortResetPending (1 ||| prc) prc) &&
    not (xhciPortResetPending (1 ||| wrc) wrc) &&
    not (xhciPortResetPending (1 ||| csc) prc) &&
    not (xhciPortResetPending 0 prc) &&
    not (xhciPortResetPending -1 prc))

check "xhciPortReady: requires CCS+PED+resetChange, rejects CSC and disconnect" (
    xhciPortReady (3 ||| prc) prc &&
    xhciPortReady (3 ||| wrc) wrc &&
    xhciPortReady 3 0 &&
    not (xhciPortReady 3 prc) &&
    not (xhciPortReady (1 ||| prc) prc) &&
    not (xhciPortReady (2 ||| prc) prc) &&
    not (xhciPortReady (3 ||| prc ||| csc) prc) &&
    not (xhciPortReady -1 prc) &&
    not (xhciPortReady -1 0))

// ---- Wave 8: SDHCI clock/wait/OCR/retry edge cases ----
check "sdClockEncode: bypass, power-of-two v1/v2, even v3+, upper bits, invalid params" (
    sdClockEncode 1 25000 25000 = 0x0001 &&
    sdClockEncode 1 25000 400 = 0x2001 &&
    sdClockEncode 1 200000 400 = -1 &&
    sdClockEncode 3 50000 25000 = 0x0101 &&
    sdClockEncode 3 200000 98 = 0xFDC1 &&
    sdClockEncode 3 200000 97 = -1 &&
    sdClockEncode -1 25000 400 = -1 &&
    sdClockEncode 6 25000 400 = -1 &&
    sdClockEncode 3 0 400 = -1 &&
    sdClockEncode 3 25000 0 = -1 &&
    sdClockEncode 3 Int32.MaxValue 1 = -1)

check "sdWaitState: pending, matched, error, removed, disconnect" (
    sdWaitState 0 1 = 0 &&
    sdWaitState 0x20 1 = 0 &&
    sdWaitState 1 1 = 1 &&
    sdWaitState 0x21 1 = 1 &&
    sdWaitState 0x8001 1 = -1 &&
    sdWaitState 0x81 1 = -1 &&
    sdWaitState 0x80 2 = -1 &&
    sdWaitState -1 1 = -1 &&
    sdWaitState -1 0x20 = -1)

check "sdOcrReady: rejects disconnect, busy, wrong window; accepts ready match" (
    sdOcrReady (0xC0300000) 0x00300000 &&
    sdOcrReady (0x80060000) 0x00060000 &&
    not (sdOcrReady -1 0x00300000) &&
    not (sdOcrReady 0x00300000 0x00300000) &&
    not (sdOcrReady (0xC0000000) 0x00300000) &&
    not (sdOcrReady 0 0x00300000))

check "sdReadRetryable: plain transport errors retry, removal/fatal/disconnect do not" (
    sdReadRetryable 0x00010000 &&
    sdReadRetryable 0x00770000 &&
    not (sdReadRetryable 0) &&
    not (sdReadRetryable 0x00010080) &&
    not (sdReadRetryable 0x00090000) &&
    not (sdReadRetryable 0x02010000) &&
    not (sdReadRetryable -1))

// ---- Wave 8: HDA CORB/RIRB/ring delta edge cases ----
check "hdaCorbNext: increments and wraps at 255 -> 0" (
    hdaCorbNext 0 = 1 &&
    hdaCorbNext 254 = 255 &&
    hdaCorbNext 255 = 0 &&
    hdaCorbNext -1 = 0 &&
    hdaCorbNext 511 = 0)

check "hdaRirbNext: disconnect (-2), empty (-1), advance and wrap (0..255)" (
    hdaRirbNext 0xFFFF 0 = -2 &&
    hdaRirbNext -1 0 = -2 &&
    hdaRirbNext 0 0 = -1 &&
    hdaRirbNext 5 5 = -1 &&
    hdaRirbNext 0x105 5 = -1 &&
    hdaRirbNext 1 0 = 1 &&
    hdaRirbNext 255 254 = 255 &&
    hdaRirbNext 0 255 = 0 &&
    hdaRirbNext 3 255 = 0 &&
    hdaRirbNext 1 256 = 1)

check "hdaRirbStsClear: masks RINTFL|RIRBOIS (0x05), zero on disconnect" (
    hdaRirbStsClear 0 = 0 &&
    hdaRirbStsClear 1 = 1 &&
    hdaRirbStsClear 4 = 4 &&
    hdaRirbStsClear 5 = 5 &&
    hdaRirbStsClear 0xFA = 0 &&
    hdaRirbStsClear 0xFF = 0 &&
    hdaRirbStsClear -1 = 0)

check "hdaRingDelta: normal advance, wrap, disconnect, out-of-range, non-positive size" (
    hdaRingDelta 512 0 32768 = 512 &&
    hdaRingDelta 0 0 32768 = 0 &&
    hdaRingDelta 128 32640 32768 = 256 &&
    hdaRingDelta 32767 0 32768 = 32767 &&
    hdaRingDelta -1 0 32768 = -1 &&
    hdaRingDelta 0 -1 32768 = -1 &&
    hdaRingDelta 32768 0 32768 = -1 &&
    hdaRingDelta 0 32768 32768 = -1 &&
    hdaRingDelta 0 0 0 = -1 &&
    hdaRingDelta 0 0 -1 = -1)

// ---- Wave 8: xHCI 64 KiB boundary split & TD Size edge cases ----
check "xhciBoundary64k: aligned, unaligned, last byte, 64-bit addresses" (
    xhciBoundary64k 0x10000L = 65536 &&
    xhciBoundary64k 0x10001L = 65535 &&
    xhciBoundary64k 0x1F000L = 4096 &&
    xhciBoundary64k 0x1FFFFL = 1 &&
    xhciBoundary64k 0x100000000L = 65536 &&
    xhciBoundary64k 0x10000FFFFL = 1)

check "xhciBulkTrbCount: aligned, unaligned, ZLP, 2 MiB max, overflow-safe" (
    xhciBulkTrbCount 0x10000L 0 false = 0 &&
    xhciBulkTrbCount 0x10000L 0 true = 1 &&
    xhciBulkTrbCount 0x10000L 65536 false = 1 &&
    xhciBulkTrbCount 0x10000L 65537 false = 2 &&
    xhciBulkTrbCount 0x10000L 65536 true = 2 &&
    xhciBulkTrbCount 0x1FFFFL 1 false = 1 &&
    xhciBulkTrbCount 0x1FFFFL 65537 false = 2 &&
    xhciBulkTrbCount 0x1FFFFL 65538 false = 3 &&
    xhciBulkTrbCount 0x1FFFFL 2097152 false = 33 &&
    xhciBulkTrbCount 0x1FFFFL Int32.MaxValue false = 32769)

check "xhciBulkChunkLen: clamps to remaining or 64 KiB boundary" (
    xhciBulkChunkLen 0x10000L 0 = 0 &&
    xhciBulkChunkLen 0x10000L -10 = 0 &&
    xhciBulkChunkLen 0x10000L 4096 = 4096 &&
    xhciBulkChunkLen 0x10000L 131072 = 65536 &&
    xhciBulkChunkLen 0x1FFFFL 100 = 1 &&
    xhciBulkChunkLen 0x1F800L 4096 = 2048)

check "xhciTdSize: last=0, clamp 31, unaligned split, ZLP, invalid mps, overflow-safe" (
    xhciTdSize 65536 65536 512 true = 0 &&
    xhciTdSize 65536 4096 512 false = 31 &&
    xhciTdSize 65536 64000 512 false = 3 &&
    xhciTdSize 65536 65536 512 false = 0 &&
    xhciTdSize 70000 65536 512 false = 9 &&
    xhciTdSize 70000 65535 512 false = 10 &&
    xhciTdSize 65536 4096 0 false = 0 &&
    xhciTdSize 0 0 512 false = 0 &&
    xhciTdSize Int32.MaxValue 0 512 false = 31)

// ---- Wave 9: xHCI endpoint-state/disconnect & BT HCI/ACL framing source sync ----
check "source sync: xhciEpReadyAction" (containsBlock "drivers/usb/xhci.fs" """let xhciEpReadyAction (epState: int) (needsDequeue: bool) (disconnected: bool) : int =
    if disconnected then -1
    elif epState = 2 then 1
    elif epState = 3 && needsDequeue then 2
    elif epState = 1 || epState = 3 then 0
    else -2""")

check "source sync: xhciEpStopAction" (containsBlock "drivers/usb/xhci.fs" """let xhciEpStopAction (epState: int) (disconnected: bool) : int =
    if disconnected then -1
    elif epState = 2 then 1
    elif epState = 3 then 2
    elif epState = 1 then 3
    else -2""")

check "source sync: xhciEpPostStopAction" (containsBlock "drivers/usb/xhci.fs" """let xhciEpPostStopAction (stopCc: int) (epStateAfter: int) (disconnected: bool) : int =
    if disconnected then -1
    elif stopCc = CC_SUCCESS then 2
    elif epStateAfter = 2 then 1
    elif stopCc = 19 && epStateAfter = 3 then 2
    else 0""")

check "source sync: xhciEpCmdStatus" (containsBlock "drivers/usb/xhci.fs" """let xhciEpCmdStatus (cc: int) (disconnected: bool) : int =
    if disconnected || cc = XHCI_CC_GONE then USB_EGONE
    else usbCcStatus cc""")

let xhciTextW9 = File.ReadAllText(Path.Combine(repoRoot, "drivers/usb/xhci.fs")).Replace("\r\n", "\n")
check "xhci.fs guards usbClsSetDequeue/ResetEp/EpReady/Stop/HubService on disconnect" (
    xhciTextW9.Contains("if disconnected || not (dmaBufValid ring) then") &&
    xhciTextW9.Contains("let action = xhciEpReadyAction ep.epState needsDequeue disconnected") &&
    xhciTextW9.Contains("let action = xhciEpStopAction ep.epState disconnected") &&
    xhciTextW9.Contains("let next = xhciEpPostStopAction stopped ep.epState (stopped = XHCI_CC_GONE || xhciDisconnected hc)") &&
    xhciTextW9.Contains("usbClsDone m (xhciEpCmdStatus cc gone)") &&
    xhciTextW9.Contains("if xhciDisconnected hc then\n                        kWrDeadline state sampleOffset deadlineNever\n                        dev.failed <- 1"))

let xhciRecText = File.ReadAllText(Path.Combine(repoRoot, "drivers/usb/xhci_recovery.fs")).Replace("\r\n", "\n")
check "xhci_recovery.fs guards READ CAPACITY against all-ones disconnect" (
    xhciRecText.Contains("require (not (isOnes32 capLast) && not (isOnes32 capBytes)) \"USB recovery capacity disconnected\""))

check "source sync: btHciEventLen" (containsBlock "drivers/usb/bt_usb.fs" """let btHciEventLen (paramLen: int) : int =
    if paramLen < 0 || paramLen > 255 then -1 else 2 + paramLen""")

check "source sync: btHciCmdLenValid" (containsBlock "drivers/usb/bt_usb.fs" """let btHciCmdLenValid (paramLen: int) (maxCmdBytes: int) : bool =
    paramLen >= 0 && paramLen <= 255 && 3 + paramLen <= maxCmdBytes""")

check "source sync: btHciCmdReplyValid" (containsBlock "drivers/usb/bt_usb.fs" """let btHciCmdReplyValid (code: int) (n: int) : bool =
    if code = 0x0E then n >= 5 && n <= 257
    elif code = 0x0F then n = 6
    else true""")

check "source sync: btAclFrameLen" (containsBlock "drivers/usb/bt_usb.fs" """let btAclFrameLen (aclLen: int) (maxBytes: int) : int =
    if aclLen < 0 then -1
    else
        let total = 4 + aclLen
        if total > maxBytes then -1 else total""")

check "source sync: btAclHandleMatch" (containsBlock "drivers/usb/bt_usb.fs" """let btAclHandleMatch (rawHandle: int) (expected: int) : bool =
    expected <> 0 && (rawHandle &&& 0xDFFF) = (expected &&& 0xFFF)""")

check "source sync: btL2capFrameValid" (containsBlock "drivers/usb/bt_usb.fs" """let btL2capFrameValid (totalLen: int) (l2capLen: int) : bool =
    totalLen >= 8 && l2capLen >= 0 && l2capLen = totalLen - 8""")

check "source sync: btL2capSigAdvance" (containsBlock "drivers/usb/bt_usb.fs" """let btL2capSigAdvance (pos: int) (sigLen: int) (totalLen: int) : int =
    if pos < 8 || sigLen < 0 || pos + 4 > totalLen then -1
    elif sigLen > totalLen - (pos + 4) then -1
    else pos + 4 + sigLen""")

check "source sync: btVoiceFrameValid" (containsBlock "drivers/usb/bt_usb.fs" """let btVoiceFrameValid (payloadLen: int) (maxVoiceBytes: int) : bool =
    payloadLen >= 0 && payloadLen <= maxVoiceBytes""")

// ---- Wave 9: xHCI endpoint-state / post-stop / cmd-status edge cases ----
check "xhciEpReadyAction: disconnect, halted, stopped+needsDequeue, running/stopped, invalid" (
    xhciEpReadyAction 1 false true = -1 &&
    xhciEpReadyAction 2 true true = -1 &&
    xhciEpReadyAction 2 false false = 1 &&
    xhciEpReadyAction 2 true false = 1 &&
    xhciEpReadyAction 3 true false = 2 &&
    xhciEpReadyAction 3 false false = 0 &&
    xhciEpReadyAction 1 false false = 0 &&
    xhciEpReadyAction 1 true false = 0 &&
    xhciEpReadyAction 0 false false = -2 &&
    xhciEpReadyAction 4 false false = -2 &&
    xhciEpReadyAction 7 false false = -2)

check "xhciEpStopAction: disconnect, halted, stopped, running, disabled/error/reserved" (
    xhciEpStopAction 1 true = -1 &&
    xhciEpStopAction 2 false = 1 &&
    xhciEpStopAction 3 false = 2 &&
    xhciEpStopAction 1 false = 3 &&
    xhciEpStopAction 0 false = -2 &&
    xhciEpStopAction 4 false = -2 &&
    xhciEpStopAction 5 false = -2)

check "xhciEpPostStopAction: disconnect, success, race to halted, ctx err while stopped, timeout/other" (
    xhciEpPostStopAction CC_SUCCESS 3 true = -1 &&
    xhciEpPostStopAction 0 1 true = -1 &&
    xhciEpPostStopAction CC_SUCCESS 3 false = 2 &&
    xhciEpPostStopAction CC_SUCCESS 1 false = 2 &&
    xhciEpPostStopAction 19 2 false = 1 &&
    xhciEpPostStopAction 0 2 false = 1 &&
    xhciEpPostStopAction 19 3 false = 2 &&
    xhciEpPostStopAction 19 0 false = 0 &&
    xhciEpPostStopAction 0 1 false = 0 &&
    xhciEpPostStopAction 6 1 false = 0)

check "xhciEpCmdStatus: disconnect forces USB_EGONE, otherwise delegates to usbCcStatus" (
    xhciEpCmdStatus CC_SUCCESS true = USB_EGONE &&
    xhciEpCmdStatus 0 true = USB_EGONE &&
    xhciEpCmdStatus 6 true = USB_EGONE &&
    xhciEpCmdStatus CC_SUCCESS false = 0 &&
    xhciEpCmdStatus 0 false = USB_ETIMEDOUT &&
    xhciEpCmdStatus 6 false = USB_ESTALL &&
    xhciEpCmdStatus 26 false = USB_ECANCELED)

// ---- Wave 9: BT HCI event, command, ACL, L2CAP, and voice framing edge cases ----
check "btHciEventLen: 0..255 valid, negative or >255 rejected" (
    btHciEventLen 0 = 2 &&
    btHciEventLen 1 = 3 &&
    btHciEventLen 255 = 257 &&
    btHciEventLen -1 = -1 &&
    btHciEventLen 256 = -1)

check "btHciCmdLenValid: 0..255 within maxCmdBytes" (
    btHciCmdLenValid 0 258 &&
    btHciCmdLenValid 255 258 &&
    not (btHciCmdLenValid 256 258) &&
    not (btHciCmdLenValid -1 258) &&
    not (btHciCmdLenValid 10 12) &&
    btHciCmdLenValid 10 13)

check "btHciCmdReplyValid: 0x0E >=5 && <=257, 0x0F =6, other events pass" (
    btHciCmdReplyValid 0x0E 5 &&
    btHciCmdReplyValid 0x0E 6 &&
    btHciCmdReplyValid 0x0E 257 &&
    not (btHciCmdReplyValid 0x0E 4) &&
    not (btHciCmdReplyValid 0x0E 258) &&
    btHciCmdReplyValid 0x0F 6 &&
    not (btHciCmdReplyValid 0x0F 5) &&
    not (btHciCmdReplyValid 0x0F 7) &&
    btHciCmdReplyValid 0x05 6 &&
    btHciCmdReplyValid 0x10 3)

check "btAclFrameLen: 0..253 within maxEvent=257, oversized/negative rejected" (
    btAclFrameLen 0 257 = 4 &&
    btAclFrameLen 4 257 = 8 &&
    btAclFrameLen 253 257 = 257 &&
    btAclFrameLen 254 257 = -1 &&
    btAclFrameLen 65535 257 = -1 &&
    btAclFrameLen -1 257 = -1)

check "btAclHandleMatch: PB=0/2 accepted, PB=1/3 and BC!=0 and handle=0 rejected" (
    btAclHandleMatch 0x0042 0x0042 &&
    btAclHandleMatch 0x2042 0x0042 &&
    not (btAclHandleMatch 0x1042 0x0042) &&
    not (btAclHandleMatch 0x3042 0x0042) &&
    not (btAclHandleMatch 0x4042 0x0042) &&
    not (btAclHandleMatch 0x8042 0x0042) &&
    not (btAclHandleMatch 0x0000 0x0000) &&
    not (btAclHandleMatch 0x2043 0x0042))

check "btL2capFrameValid: exact totalLen-8 match, truncated and mismatch rejected" (
    btL2capFrameValid 8 0 &&
    btL2capFrameValid 18 10 &&
    not (btL2capFrameValid 7 0) &&
    not (btL2capFrameValid 4 0) &&
    not (btL2capFrameValid 18 9) &&
    not (btL2capFrameValid 18 11) &&
    not (btL2capFrameValid 18 -1))

check "btL2capSigAdvance: exact boundary, multi-PDU, truncation, overflow-safe" (
    btL2capSigAdvance 8 4 16 = 16 &&
    btL2capSigAdvance 8 4 24 = 16 &&
    btL2capSigAdvance 16 4 24 = 24 &&
    btL2capSigAdvance 8 0 12 = 12 &&
    btL2capSigAdvance 7 0 12 = -1 &&
    btL2capSigAdvance 8 -1 16 = -1 &&
    btL2capSigAdvance 8 5 16 = -1 &&
    btL2capSigAdvance 13 0 16 = -1 &&
    btL2capSigAdvance 8 Int32.MaxValue 16 = -1)

check "btVoiceFrameValid: 0..48 valid, >48 or negative rejected" (
    btVoiceFrameValid 0 48 &&
    btVoiceFrameValid 48 48 &&
    not (btVoiceFrameValid 49 48) &&
    not (btVoiceFrameValid 255 48) &&
    not (btVoiceFrameValid -1 48))

// ---- Wave 10: BT firmware / TLV / WMT / DDC source sync ----
check "source sync: btIntelTlvAdvance" (containsBlock "drivers/usb/bt_usb.fs" """let btIntelTlvAdvance (pos: int) (size: int) (total: int) : int =
    if pos < 1 || size < 0 || total < 2 || pos > total - 2 then -1
    elif size > total - (pos + 2) then -1
    else pos + 2 + size""")

check "source sync: btIntelVersionResult" (containsBlock "drivers/usb/bt_usb.fs" """let btIntelVersionResult (valid: bool) (pos: int) (total: int) (cnvi: int) (cnvr: int) (mode: int) (secure: int) : int =
    if not valid || pos <> total then USB_EPROTO
    elif (cnvi &&& 0x0FFF) <> 0x0400 || (cnvr &&& 0x0FFF) <> 0x0410 then -95
    elif mode = 3 || (mode = 1 && secure = 0) then mode
    else -95""")

check "source sync: btIntelImageHeaderValid" (containsBlock "drivers/usb/bt_usb.fs" """let btIntelImageHeaderValid (size: int) (rsaType: int) (ecdsaVer: int) (ecdsaType: int) : bool =
    size > 964 && rsaType = 0x00010000 && ecdsaVer = 6 && ecdsaType = 0x00020000""")

check "source sync: btIntelImageCmdLen" (containsBlock "drivers/usb/bt_usb.fs" """let btIntelImageCmdLen (pos: int) (head: int) (paramLen: int) (size: int) : int =
    if pos < 964 || head < 964 || head > pos || pos >= size || size - pos < 3 then -1
    elif paramLen < 0 || paramLen > 255 then -1
    else
        let len = 3 + paramLen
        if len > size - pos || pos - head > 252 - len then -1
        else len""")

check "source sync: btIntelDdcEntryLen" (containsBlock "drivers/usb/bt_usb.fs" """let btIntelDdcEntryLen (lenByte: int) (pos: int) (size: int) : int =
    if pos < 0 || pos >= size || lenByte < 0 || lenByte > 255 then -1
    else
        let n = 1 + lenByte
        if n < 3 || n > 255 || n > size - pos then -1
        else n""")

check "source sync: btMtkWmtExpectedLen" (containsBlock "drivers/usb/bt_usb.fs" """let btMtkWmtExpectedLen (op: int) : int =
    if op = 6 then 9 else 7""")

check "source sync: btMtkWmtReplyStatus" (containsBlock "drivers/usb/bt_usb.fs" """let btMtkWmtReplyStatus (op: int) (n: int) (evt: int) (evtLen: int) (wmtFlag: int) (wmtOp: int) (wmtLen: int) (b6: int) (b7: int) (b8: int) : int =
    let expected = btMtkWmtExpectedLen op
    if n = 0 then USB_ETIMEDOUT
    elif n < 0 then n
    elif n <> expected || evt <> 0xE4 || wmtFlag <> 2 || wmtOp <> op || evtLen <> n - 2 || wmtLen <> n - 6 then USB_EPROTO
    elif op = 6 then
        if b7 = 4 && b8 = 4 then 0 else USB_EPROTO
    else b6""")

check "source sync: btMtkImageSectionsValid" (containsBlock "drivers/usb/bt_usb.fs" """let btMtkImageSectionsValid (size: int) (sections: int) : bool =
    size >= 96 && sections > 0 && sections <= (size - 96) / 64""")

check "source sync: btMtkImageSectionValid" (containsBlock "drivers/usb/bt_usb.fs" """let btMtkImageSectionValid (size: int) (sections: int) (off: int) (count: int) : bool =
    if not (btMtkImageSectionsValid size sections) || count < 0 then false
    elif count = 0 then true
    else
        let dataStart = 96 + sections * 64
        off >= dataStart && off <= size && count <= size - off""")

check "source sync: btMtkImageChunkFlag" (containsBlock "drivers/usb/bt_usb.fs" """let btMtkImageChunkFlag (pos: int) (chunkLen: int) (count: int) : int =
    if pos = 0 then 1
    elif chunkLen = count - pos then 3
    else 2""")

// ---- Wave 10: xHCI disconnect + descriptor / endpoint / MSC source sync ----
check "source sync: xhciWaitResult" (containsBlock "drivers/usb/xhci.fs" """let xhciWaitResult (found: bool) (cc: int) (gone: bool) : int =
    if found then cc
    elif gone then XHCI_CC_GONE
    else XHCI_CC_TIMEOUT""")

check "source sync: xhciEp0MaxPacket" (containsBlock "drivers/usb/xhci.fs" """let xhciEp0MaxPacket (spd: int) =
    if spd = XSPEED_LOW then 8
    elif spd = XSPEED_FULL then 8
    elif spd = XSPEED_HIGH then 64
    elif spd = XSPEED_SUPER then 512
    else 64""")

check "source sync: xhciDciFromAddr" (containsBlock "drivers/usb/xhci.fs" """let xhciDciFromAddr (addr: int) : int =
    (addr &&& 15) * 2 + ((addr >>> 7) &&& 1)""")

check "source sync: xhciDescStepValid" (containsBlock "drivers/usb/xhci.fs" """let xhciDescStepValid (pos: int) (len: int) (cfgLen: int) : bool =
    pos >= 0 && len >= 2 && cfgLen >= 0 && pos <= cfgLen && len <= cfgLen - pos""")

check "source sync: xhciEpDescValid" (containsBlock "drivers/usb/xhci.fs" """let xhciEpDescValid (dci: int) (xferType: int) (packet: int) (addMask: int) (occupied: bool) (dropping: bool) : bool =
    if dci < 2 || dci > 31 || xferType <= 0 || xferType > 3 || (packet <= 0 && xferType <> 1) then false
    else
        let flag = 1 <<< dci
        (addMask &&& flag) = 0 && (not occupied || dropping)""")

check "source sync: xhciSsEpCompValid" (containsBlock "drivers/usb/xhci.fs" """let xhciSsEpCompValid (burst: int) (mult: int) (periodic: bool) (esit: int) (packet: int) : bool =
    burst >= 0 && burst <= 15 && mult >= 0 && mult <= 2 &&
    (not periodic || (packet > 0 && esit > 0 && esit <= packet * (burst + 1) * (mult + 1)))""")

check "source sync: xhciFsEp0PacketValid" (containsBlock "drivers/usb/xhci.fs" """let xhciFsEp0PacketValid (packet: int) : bool =
    packet = 8 || packet = 16 || packet = 32 || packet = 64""")

check "source sync: xhciHubDescValid" (containsBlock "drivers/usb/xhci.fs" """let xhciHubDescValid (descType: int) (ports: int) (packet: int) (maxPorts: int) : bool =
    descType = USB_DESC_HUB && ports > 0 && ports <= maxPorts && packet >= ports / 8 + 1""")

check "source sync: xhciStringDescLenValid" (containsBlock "drivers/usb/xhci.fs" """let xhciStringDescLenValid (len: int) (descType: int) (minLen: int) (maxLen: int) : bool =
    descType = 3 && len >= minLen && len <= maxLen && (len &&& 1) = 0""")

check "source sync: usbMscCswValid" (containsBlock "drivers/usb/xhci.fs" """let usbMscCswValid (cswCc: int) (sigVal: int) (cswTag: int) (expectedTag: int) (status: int) (dataCc: int) (residue: int) : bool =
    cswCc = CC_SUCCESS && sigVal = CSW_SIG && cswTag = expectedTag && status >= 0 && status <= 1 &&
    (status <> 0 || (dataCc = CC_SUCCESS && residue = 0))""")

check "source sync: xhciMscCapacityValid" (containsBlock "drivers/usb/xhci.fs" """let xhciMscCapacityValid (lastLba: int64) (blockSize: int) : bool =
    lastLba >= 0L && lastLba < 4294967295L && blockSize >= 512 && blockSize <= 65536 && blockSize % 512 = 0""")

// ---- Wave 10: BT firmware / TLV / WMT / DDC edge cases ----
check "btIntelTlvAdvance: valid, zero-len, truncated, negative, overflow-safe" (
    btIntelTlvAdvance 1 4 7 = 7 &&
    btIntelTlvAdvance 1 0 3 = 3 &&
    btIntelTlvAdvance 1 5 7 = -1 &&
    btIntelTlvAdvance 1 0 2 = -1 &&
    btIntelTlvAdvance 0 0 4 = -1 &&
    btIntelTlvAdvance 1 -1 8 = -1 &&
    btIntelTlvAdvance 1 Int32.MaxValue 8 = -1 &&
    btIntelTlvAdvance Int32.MaxValue 0 Int32.MaxValue = -1)

check "btIntelVersionResult: valid boot/op, invalid TLV/pos, wrong cnvi/cnvr, secure boot" (
    btIntelVersionResult true 10 10 0x00100400 0x00100410 3 -1 = 3 &&
    btIntelVersionResult true 10 10 0x0400 0x0410 1 0 = 1 &&
    btIntelVersionResult true 10 10 0x0400 0x0410 1 1 = -95 &&
    btIntelVersionResult true 10 10 0x0400 0x0410 1 -1 = -95 &&
    btIntelVersionResult true 10 10 0x0401 0x0410 3 0 = -95 &&
    btIntelVersionResult true 10 10 0x0400 0x0411 3 0 = -95 &&
    btIntelVersionResult false 10 10 0x0400 0x0410 3 0 = USB_EPROTO &&
    btIntelVersionResult true 9 10 0x0400 0x0410 3 0 = USB_EPROTO &&
    btIntelVersionResult true 1 0 0 0 0 -1 = USB_EPROTO)

check "btIntelImageHeaderValid: exact RSA+ECDSA header and size > 964" (
    btIntelImageHeaderValid 965 0x00010000 6 0x00020000 &&
    not (btIntelImageHeaderValid 964 0x00010000 6 0x00020000) &&
    not (btIntelImageHeaderValid 1024 0x00010001 6 0x00020000) &&
    not (btIntelImageHeaderValid 1024 0x00010000 5 0x00020000) &&
    not (btIntelImageHeaderValid 1024 0x00010000 6 0x00020001))

check "btIntelImageCmdLen: valid fragment, 252B cap, truncation, bad indices" (
    btIntelImageCmdLen 964 964 7 974 = 10 &&
    btIntelImageCmdLen 964 964 249 1216 = 252 &&
    btIntelImageCmdLen 964 964 250 1217 = -1 &&
    btIntelImageCmdLen 1212 964 1 1220 = 4 &&
    btIntelImageCmdLen 1212 964 2 1220 = -1 &&
    btIntelImageCmdLen 964 964 7 973 = -1 &&
    btIntelImageCmdLen 964 964 0 966 = -1 &&
    btIntelImageCmdLen 963 963 0 970 = -1 &&
    btIntelImageCmdLen 970 971 0 980 = -1 &&
    btIntelImageCmdLen 964 964 -1 1000 = -1 &&
    btIntelImageCmdLen 964 964 256 2000 = -1)

check "btIntelDdcEntryLen: 3..255 valid, <3 or >255 or truncated rejected" (
    btIntelDdcEntryLen 2 0 3 = 3 &&
    btIntelDdcEntryLen 254 0 255 = 255 &&
    btIntelDdcEntryLen 1 0 10 = -1 &&
    btIntelDdcEntryLen 255 0 300 = -1 &&
    btIntelDdcEntryLen 4 6 10 = -1 &&
    btIntelDdcEntryLen 3 6 10 = 4 &&
    btIntelDdcEntryLen 2 10 10 = -1 &&
    btIntelDdcEntryLen -1 0 10 = -1)

check "btMtkWmtExpectedLen & btMtkWmtReplyStatus: op 6 (9B), other ops (7B), errors" (
    btMtkWmtExpectedLen 6 = 9 &&
    btMtkWmtExpectedLen 1 = 7 &&
    btMtkWmtReplyStatus 6 9 0xE4 7 2 6 3 0 4 4 = 0 &&
    btMtkWmtReplyStatus 6 9 0xE4 7 2 6 3 0 4 0 = USB_EPROTO &&
    btMtkWmtReplyStatus 6 7 0xE4 5 2 6 1 0 4 4 = USB_EPROTO &&
    btMtkWmtReplyStatus 1 7 0xE4 5 2 1 1 0 0 0 = 0 &&
    btMtkWmtReplyStatus 1 7 0xE4 5 2 1 1 2 0 0 = 2 &&
    btMtkWmtReplyStatus 1 7 0xE3 5 2 1 1 0 0 0 = USB_EPROTO &&
    btMtkWmtReplyStatus 1 7 0xE4 6 2 1 1 0 0 0 = USB_EPROTO &&
    btMtkWmtReplyStatus 1 7 0xE4 5 1 1 1 0 0 0 = USB_EPROTO &&
    btMtkWmtReplyStatus 1 7 0xE4 5 2 2 1 0 0 0 = USB_EPROTO &&
    btMtkWmtReplyStatus 1 7 0xE4 5 2 1 2 0 0 0 = USB_EPROTO &&
    btMtkWmtReplyStatus 1 0 0 0 0 0 0 0 0 0 = USB_ETIMEDOUT &&
    btMtkWmtReplyStatus 1 USB_EGONE 0 0 0 0 0 0 0 0 = USB_EGONE)

check "btMtkImageSectionsValid / SectionValid / ChunkFlag: bounds, overflow-safe, flags" (
    btMtkImageSectionsValid 160 1 &&
    not (btMtkImageSectionsValid 159 1) &&
    not (btMtkImageSectionsValid 160 0) &&
    not (btMtkImageSectionsValid 160 2) &&
    btMtkImageSectionValid 300 2 224 76 &&
    btMtkImageSectionValid 300 2 0 0 &&
    not (btMtkImageSectionValid 300 2 223 1) &&
    not (btMtkImageSectionValid 300 2 224 77) &&
    not (btMtkImageSectionValid 300 2 224 -1) &&
    not (btMtkImageSectionValid 300 2 224 Int32.MaxValue) &&
    btMtkImageChunkFlag 0 250 600 = 1 &&
    btMtkImageChunkFlag 250 250 600 = 2 &&
    btMtkImageChunkFlag 500 100 600 = 3 &&
    btMtkImageChunkFlag 0 100 100 = 1)

// ---- Wave 10: xHCI disconnect propagation + descriptor / endpoint / MSC edge cases ----
check "xhciWaitResult & xhciEpCmdStatus: distinct XHCI_CC_GONE vs timeout" (
    xhciWaitResult true CC_SUCCESS false = CC_SUCCESS &&
    xhciWaitResult false 0 true = XHCI_CC_GONE &&
    xhciWaitResult false 0 false = XHCI_CC_TIMEOUT &&
    xhciEpCmdStatus XHCI_CC_GONE false = USB_EGONE &&
    xhciEpCmdStatus XHCI_CC_TIMEOUT false = USB_ETIMEDOUT &&
    xhciEpCmdStatus XHCI_CC_TIMEOUT true = USB_EGONE)

check "xhciEp0MaxPacket & xhciDciFromAddr: speed MPS and EP->DCI mapping" (
    xhciEp0MaxPacket XSPEED_LOW = 8 &&
    xhciEp0MaxPacket XSPEED_FULL = 8 &&
    xhciEp0MaxPacket XSPEED_HIGH = 64 &&
    xhciEp0MaxPacket XSPEED_SUPER = 512 &&
    xhciEp0MaxPacket 0 = 64 &&
    xhciDciFromAddr 0x01 = 2 &&
    xhciDciFromAddr 0x81 = 3 &&
    xhciDciFromAddr 0x8F = 31 &&
    xhciDciFromAddr 0x181 = 3)

check "xhciDescStepValid: exact fit, min len=2, overflow-safe" (
    xhciDescStepValid 0 9 9 &&
    xhciDescStepValid 9 7 16 &&
    not (xhciDescStepValid 0 1 16) &&
    not (xhciDescStepValid 0 0 16) &&
    not (xhciDescStepValid 10 7 16) &&
    not (xhciDescStepValid 8 Int32.MaxValue 16) &&
    not (xhciDescStepValid -1 2 16))

check "xhciEpDescValid: rejects control/invalid dci/duplicate/un-dropped occupied, allows zero-BW iso" (
    xhciEpDescValid 2 2 512 0 false false &&
    xhciEpDescValid 3 1 0 0 false false &&
    not (xhciEpDescValid 3 2 0 0 false false) &&
    not (xhciEpDescValid 1 2 512 0 false false) &&
    not (xhciEpDescValid 32 2 512 0 false false) &&
    not (xhciEpDescValid 2 0 512 0 false false) &&
    not (xhciEpDescValid 2 4 512 0 false false) &&
    not (xhciEpDescValid 2 2 512 (1 <<< 2) false false) &&
    not (xhciEpDescValid 2 2 512 0 true false) &&
    xhciEpDescValid 2 2 512 0 true true)

check "xhciSsEpCompValid: burst 0..15, mult 0..2, periodic ESIT bound" (
    xhciSsEpCompValid 0 0 false 0 1024 &&
    xhciSsEpCompValid 15 2 true (1024 * 16 * 3) 1024 &&
    not (xhciSsEpCompValid 16 0 false 0 1024) &&
    not (xhciSsEpCompValid 0 3 true 1024 1024) &&
    not (xhciSsEpCompValid 0 0 true 0 1024) &&
    not (xhciSsEpCompValid 1 0 true 2049 1024) &&
    not (xhciSsEpCompValid 0 0 true 1024 0))

check "xhciFsEp0PacketValid, xhciHubDescValid, xhciStringDescLenValid" (
    xhciFsEp0PacketValid 8 &&
    xhciFsEp0PacketValid 16 &&
    xhciFsEp0PacketValid 32 &&
    xhciFsEp0PacketValid 64 &&
    not (xhciFsEp0PacketValid 0) &&
    not (xhciFsEp0PacketValid 12) &&
    not (xhciFsEp0PacketValid 128) &&
    xhciHubDescValid USB_DESC_HUB 4 1 127 &&
    xhciHubDescValid USB_DESC_HUB 8 2 127 &&
    not (xhciHubDescValid USB_DESC_HUB 8 1 127) &&
    not (xhciHubDescValid USB_DESC_HUB 0 1 127) &&
    not (xhciHubDescValid USB_DESC_HUB 128 17 127) &&
    not (xhciHubDescValid 0x28 4 1 127) &&
    xhciStringDescLenValid 4 3 4 254 &&
    xhciStringDescLenValid 254 3 4 254 &&
    not (xhciStringDescLenValid 5 3 4 254) &&
    not (xhciStringDescLenValid 2 3 4 254) &&
    not (xhciStringDescLenValid 256 3 4 254) &&
    not (xhciStringDescLenValid 4 2 4 254))

check "usbMscCswValid & xhciMscCapacityValid: signature/tag/status/residue/disconnect" (
    usbMscCswValid CC_SUCCESS CSW_SIG 7 7 0 CC_SUCCESS 0 &&
    usbMscCswValid CC_SUCCESS CSW_SIG 7 7 1 CC_SHORT_PACKET 512 &&
    not (usbMscCswValid XHCI_CC_GONE CSW_SIG 7 7 0 CC_SUCCESS 0) &&
    not (usbMscCswValid CC_SUCCESS -1 7 7 0 CC_SUCCESS 0) &&
    not (usbMscCswValid CC_SUCCESS CSW_SIG 8 7 0 CC_SUCCESS 0) &&
    not (usbMscCswValid CC_SUCCESS CSW_SIG 7 7 2 CC_SUCCESS 0) &&
    not (usbMscCswValid CC_SUCCESS CSW_SIG 7 7 0 CC_SHORT_PACKET 0) &&
    not (usbMscCswValid CC_SUCCESS CSW_SIG 7 7 0 CC_SUCCESS 1) &&
    xhciMscCapacityValid 0L 512 &&
    xhciMscCapacityValid 4294967294L 65536 &&
    not (xhciMscCapacityValid 4294967295L 512) &&
    not (xhciMscCapacityValid -1L 512) &&
    not (xhciMscCapacityValid 100L 256) &&
    not (xhciMscCapacityValid 100L 1000) &&
    not (xhciMscCapacityValid 100L 131072))

// ---- Wave 11: xHCI XHCI_CC_GONE propagation guards & usbTabletLayout pure helpers ----
let xhciTextW11 = File.ReadAllText(Path.Combine(repoRoot, "drivers/usb/xhci.fs")).Replace("\r\n", "\n")
check "xhci.fs propagates XHCI_CC_GONE in xhciAddressDevice, usbClsConfigure, usbClsBindSlot, and usbHubService" (
    xhciTextW11.Contains("if addrCc = XHCI_CC_GONE || xhciDisconnected hc then\n                putS \"[XHCI] Addr disconnected\\n\"\n                xhciFailSlot hc slot") &&
    xhciTextW11.Contains("cc <- xhciCommand hc (dmaLo32 dma) (dmaHi32 dma) 0 TRB_CONFIGURE_EP (slot <<< 24)\n            if cc = XHCI_CC_GONE then xhciFailSlot hc slot\n            else usbClsDrainEvents hc ()") &&
    xhciTextW11.Contains("let cc = usbClsConfigure hc slot (-1) 0\n            if cc <> XHCI_CC_GONE then usbClsDrainEvents hc ()") &&
    xhciTextW11.Contains("if hubCc = XHCI_CC_GONE then gone <- true") &&
    xhciTextW11.Contains("if usbHubControl hc slot 0x20 1 feature 0 0 kptrNull = XHCI_CC_GONE then gone <- true") &&
    xhciTextW11.Contains("if resetCc = XHCI_CC_GONE then gone <- true") &&
    xhciTextW11.Contains("if deqCc = XHCI_CC_GONE then gone <- true") &&
    xhciTextW11.Contains("if ready && not gone then usbHubArm hc slot dci bitmap (dev.hubPorts / 8 + 1)"))

check "source sync: xhciHidItemLen" (containsBlock "drivers/usb/xhci.fs" """let xhciHidItemLen (prefix: int) (pos: int) (length: int) : int =
    let bytes = prefix &&& 3
    if prefix = 0xFE || bytes = 3 || pos < 0 || length < 0 || pos >= length || bytes > length - pos - 1 then -1
    else bytes""")

check "source sync: xhciHidSignExtend" (containsBlock "drivers/usb/xhci.fs" """let xhciHidSignExtend (value: int) (bytes: int) : int =
    if bytes > 0 && bytes <= 2 && value >= (1 <<< (8 * bytes - 1)) then value - (1 <<< (8 * bytes))
    else value""")

check "source sync: xhciHidInputValid" (containsBlock "drivers/usb/xhci.fs" """let xhciHidInputValid (depth: int) (width: int) (count: int) (bits: int) (packet: int) : bool =
    depth > 0 && width > 0 && width <= 16 && count > 0 && packet > 0 && packet <= 0x0FFFFFFF &&
    bits >= 0 && bits <= 8 * packet && count <= (8 * packet - bits) / width""")

check "source sync: xhciHidUsageAt" (containsBlock "drivers/usb/xhci.fs" """let xhciHidUsageAt (i: int) (locals: int) (usageAtI: int) (usageLast: int) (usageMin: int) (usageMax: int) : int =
    if i < locals then usageAtI
    elif i >= 0 && usageMin >= 0 && usageMax >= usageMin then
        if i >= usageMax - usageMin then usageMax else usageMin + i
    elif locals > 0 then usageLast
    else -1""")

check "source sync: xhciHidFieldIndex" (containsBlock "drivers/usb/xhci.fs" """let xhciHidFieldIndex (page: int) (inputFlags: int) (low: int) (high: int) (width: int) (usage: int) : int =
    if page = 1 && (inputFlags &&& 4) = 0 && high > low && (usage = 0x30 || usage = 0x31) then usage - 0x30
    elif page = 1 && (inputFlags &&& 4) <> 0 && usage = 0x38 && low < 0 then 2
    elif page = 9 && width = 1 && usage >= 1 && usage <= 5 then usage + 2
    else -1""")

check "source sync: xhciHidReportIdValid" (containsBlock "drivers/usb/xhci.fs" """let xhciHidReportIdValid (bits: int) (value: int) : bool =
    bits = 0 && value > 0 && value <= 255""")

check "xhciHidItemLen: 0/1/2-byte items, rejects long item 0xFE, 4-byte code 3, truncation, bad indices" (
    xhciHidItemLen 0xC0 0 1 = 0 &&
    xhciHidItemLen 0x05 0 2 = 1 &&
    xhciHidItemLen 0x26 0 3 = 2 &&
    xhciHidItemLen 0x26 0 2 = -1 &&
    xhciHidItemLen 0x05 1 2 = -1 &&
    xhciHidItemLen 0xFE 0 10 = -1 &&
    xhciHidItemLen 0x03 0 10 = -1 &&
    xhciHidItemLen 0x05 -1 10 = -1 &&
    xhciHidItemLen 0x05 10 10 = -1)

check "xhciHidSignExtend: 0/1/2-byte signed and unsigned boundaries" (
    xhciHidSignExtend 0 0 = 0 &&
    xhciHidSignExtend 0x7F 1 = 127 &&
    xhciHidSignExtend 0x80 1 = -128 &&
    xhciHidSignExtend 0xFF 1 = -1 &&
    xhciHidSignExtend 0x7FFF 2 = 32767 &&
    xhciHidSignExtend 0x8000 2 = -32768 &&
    xhciHidSignExtend 0xFFFF 2 = -1 &&
    xhciHidSignExtend 0x80 3 = 0x80)

check "xhciHidInputValid: bounds width, count, bits, packet, overflow-safe" (
    xhciHidInputValid 1 16 2 8 8 &&
    xhciHidInputValid 1 1 56 8 8 &&
    not (xhciHidInputValid 1 1 57 8 8) &&
    not (xhciHidInputValid 0 8 1 0 8) &&
    not (xhciHidInputValid 1 0 1 0 8) &&
    not (xhciHidInputValid 1 17 1 0 8) &&
    not (xhciHidInputValid 1 8 0 0 8) &&
    not (xhciHidInputValid 1 8 1 -1 8) &&
    not (xhciHidInputValid 1 8 1 65 8) &&
    not (xhciHidInputValid 1 8 1 0 0) &&
    not (xhciHidInputValid 1 8 1 0 0x10000000))

check "xhciHidUsageAt: local list, usage range clamp, fallback last, overflow-safe, empty" (
    xhciHidUsageAt 0 2 0x30 0x31 -1 -1 = 0x30 &&
    xhciHidUsageAt 1 2 0x31 0x31 -1 -1 = 0x31 &&
    xhciHidUsageAt 2 2 -1 0x31 -1 -1 = 0x31 &&
    xhciHidUsageAt 0 0 -1 -1 1 5 = 1 &&
    xhciHidUsageAt 2 0 -1 -1 1 5 = 3 &&
    xhciHidUsageAt 9 0 -1 -1 1 5 = 5 &&
    xhciHidUsageAt 5 0 -1 -1 (Int32.MaxValue - 2) Int32.MaxValue = Int32.MaxValue &&
    xhciHidUsageAt 0 0 -1 -1 -1 -1 = -1)

check "xhciHidFieldIndex: abs X/Y, rel wheel, buttons 1..5, rejects wrong page/flags/ranges" (
    xhciHidFieldIndex 1 2 0 32767 16 0x30 = 0 &&
    xhciHidFieldIndex 1 2 0 32767 16 0x31 = 1 &&
    xhciHidFieldIndex 1 6 0 32767 16 0x30 = -1 &&
    xhciHidFieldIndex 1 2 10 10 16 0x30 = -1 &&
    xhciHidFieldIndex 1 6 -127 127 8 0x38 = 2 &&
    xhciHidFieldIndex 1 2 -127 127 8 0x38 = -1 &&
    xhciHidFieldIndex 1 6 0 127 8 0x38 = -1 &&
    xhciHidFieldIndex 9 2 0 1 1 1 = 3 &&
    xhciHidFieldIndex 9 2 0 1 1 5 = 7 &&
    xhciHidFieldIndex 9 2 0 1 1 6 = -1 &&
    xhciHidFieldIndex 9 2 0 1 2 1 = -1)

check "xhciHidReportIdValid: requires bits=0 and 1..255" (
    xhciHidReportIdValid 0 1 &&
    xhciHidReportIdValid 0 255 &&
    not (xhciHidReportIdValid 8 1) &&
    not (xhciHidReportIdValid 0 0) &&
    not (xhciHidReportIdValid 0 256) &&
    not (xhciHidReportIdValid 0 -1))

// ---- Wave 12: hubInitPending sentinel separation, XHCI_CC_GONE hub propagation, usbClsEpContext & usbHubControl ----
let xhciTextW12 = File.ReadAllText(Path.Combine(repoRoot, "drivers/usb/xhci.fs")).Replace("\r\n", "\n")

check "source sync: xhciEpCtxOffset" (containsBlock "drivers/usb/xhci.fs" """let xhciEpCtxOffset (dci: int) (ctxSize: int) : int =
    if dci < 1 || dci > 31 || (ctxSize <> 32 && ctxSize <> 64) then -1
    else dci * ctxSize""")

check "source sync: xhciHubControlResult" (containsBlock "drivers/usb/xhci.fs" """let xhciHubControlResult (cc: int) (resetCc: int) : int =
    if cc = 6 && resetCc = XHCI_CC_GONE then XHCI_CC_GONE
    else cc""")

check "source sync: xhciHubDebounceAction" (containsBlock "drivers/usb/xhci.fs" """let xhciHubDebounceAction (cutoffPassed: bool) (statusOk: bool) (statusGone: bool) (changed: bool) (level: int) (prevLevel: int) (clearOk: bool) (clearGone: bool) (stablePassed: bool) : int =
    if cutoffPassed then 3
    elif statusGone then XHCI_CC_GONE
    elif not statusOk then 4
    elif changed && clearGone then XHCI_CC_GONE
    elif changed && not clearOk then 4
    elif changed || level <> prevLevel then 1
    elif stablePassed then 2
    else 0""")

check "xhci.fs separates hubInitPending: bool from dev.hubEvent = -1 sentinel" (
    xhciTextW12.Contains("hubInitPending: bool[]") &&
    xhciTextW12.Contains("hc.hubInitPending.[slot] <- false") &&
    xhciTextW12.Contains("hc.hubInitPending.[slot] <- true") &&
    xhciTextW12.Contains("let initPending = hc.hubInitPending.[slot]") &&
    xhciTextW12.Contains("let event = if boot && not initPending && dev.hubEvent <> XHCI_CC_GONE then 0 else dev.hubEvent") &&
    xhciTextW12.Contains("let mutable gone = event = XHCI_CC_GONE") &&
    xhciTextW12.Contains("if hc.hubInitPending.[slot] || not (deadlineIsNever (kRdDeadline state 0<bytes>)) then") &&
    not (xhciTextW12.Contains("dev.hubEvent <- -1")) &&
    not (xhciTextW12.Contains("dev.hubEvent <> -1")) &&
    not (xhciTextW12.Contains("dev.hubEvent = -1")) &&
    not (xhciTextW12.Contains("event = -1")))

check "xhci.fs usbHubControl/usbClsCtrl/usbClsServe do not discard XHCI_CC_GONE or disconnect on EP0 control" (
    containsBlock "drivers/usb/xhci.fs" """let private usbEp0CtrlResult (hc: Controller) (slot: int) (cc: int) =
    let finalCc = if cc = 6 then xhciHubControlResult cc (usbClsResetEp hc slot 1) else cc
    if finalCc = XHCI_CC_GONE || xhciDisconnected hc then
        xhciFailSlot hc slot
        XHCI_CC_GONE
    else finalCc""" &&
    containsBlock "drivers/usb/xhci.fs" """let private usbHubControl (hc: Controller) slot bm request value index len buf =
    usbEp0CtrlResult hc slot (xhciControlXfer hc slot bm request value index len buf (bm >>> 7))""" &&
    xhciTextW12.Contains("let cc = usbEp0CtrlResult hc slot (xhciControlXfer hc slot bm rq value index len dmaData dir)") &&
    xhciTextW12.Contains("cc2 <- usbEp0CtrlResult hc slot cc2"))

check "xhci.fs propagates XHCI_CC_GONE from usbHubScanPort, usbHubDebounce, and usbClsEpContext" (
    xhciTextW12.Contains("let off = xhciEpCtxOffset dci hc.xhciCtxSize") &&
    xhciTextW12.Contains("if off < 0 || not (dmaBufValid out) then kptrNull") &&
    xhciTextW12.Contains("if usbHubClearPortChanges hc slot port status = XHCI_CC_GONE then XHCI_CC_GONE") &&
    xhciTextW12.Contains("if resetCc = XHCI_CC_GONE then XHCI_CC_GONE") &&
    xhciTextW12.Contains("if recCc = XHCI_CC_GONE then XHCI_CC_GONE") &&
    xhciTextW12.Contains("if usbHubDebounce hc slot port p = XHCI_CC_GONE then gone <- true") &&
    xhciTextW12.Contains("if usbHubScanPort hc boot slot port = XHCI_CC_GONE then gone <- true") &&
    xhciTextW12.Contains("if usbHubScanPort hc false dev.parent dev.port = XHCI_CC_GONE then") &&
    xhciTextW12.Contains("kWrDeadline state sampleOffset (if gone then deadlineNever else earliestHubSample)") &&
    xhciTextW12.Contains("if gone then dev.failed <- 1\n                elif initPending || changed then usbHubArm"))

check "xhci.fs usbClsEpReady and usbClsStop reuse cached disconnected result" (
    xhciTextW12.Contains("let disconnected = xhciDisconnected hc\n    if disconnected then\n        xhciFailSlot hc slot\n        XHCI_CC_GONE") &&
    xhciTextW12.Contains("let action = xhciEpReadyAction ep.epState needsDequeue disconnected") &&
    xhciTextW12.Contains("let disconnected = xhciDisconnected hc\n        if disconnected then\n            xhciFailSlot hc slot") &&
    xhciTextW12.Contains("let action = xhciEpStopAction ep.epState disconnected"))

check "xhciEpCtxOffset: valid DCI 1..31 with 32/64B context, rejects bad DCI or ctxSize" (
    xhciEpCtxOffset 1 32 = 32 &&
    xhciEpCtxOffset 31 32 = 992 &&
    xhciEpCtxOffset 1 64 = 64 &&
    xhciEpCtxOffset 31 64 = 1984 &&
    xhciEpCtxOffset 0 32 = -1 &&
    xhciEpCtxOffset -1 32 = -1 &&
    xhciEpCtxOffset 32 32 = -1 &&
    xhciEpCtxOffset 1 0 = -1 &&
    xhciEpCtxOffset 1 16 = -1 &&
    xhciEpCtxOffset 1 48 = -1 &&
    xhciEpCtxOffset 1 128 = -1)

check "xhciHubControlResult: negative disconnect check on stall reset, preserves other codes" (
    xhciHubControlResult CC_SUCCESS CC_SUCCESS = CC_SUCCESS &&
    xhciHubControlResult XHCI_CC_GONE CC_SUCCESS = XHCI_CC_GONE &&
    xhciHubControlResult 6 CC_SUCCESS = 6 &&
    xhciHubControlResult 6 0 = 6 &&
    xhciHubControlResult 6 XHCI_CC_GONE = XHCI_CC_GONE &&
    xhciHubControlResult 0 XHCI_CC_GONE = 0)

check "xhciHubDebounceAction: cutoff, disconnect, error, clear failure, edge reset, finish, wait" (
    xhciHubDebounceAction true true false false 1 1 true false true = 3 &&
    xhciHubDebounceAction true false true false 0 0 true false false = 3 &&
    xhciHubDebounceAction false false true false 0 0 true false false = XHCI_CC_GONE &&
    xhciHubDebounceAction false false false false 0 0 true false false = 4 &&
    xhciHubDebounceAction false true false true 1 1 false true false = XHCI_CC_GONE &&
    xhciHubDebounceAction false true false true 1 1 false false false = 4 &&
    xhciHubDebounceAction false true false true 1 1 true false true = 1 &&
    xhciHubDebounceAction false true false false 1 0 true false true = 1 &&
    xhciHubDebounceAction false true false false 0 1 true false true = 1 &&
    xhciHubDebounceAction false true false false 1 1 true false true = 2 &&
    xhciHubDebounceAction false true false false 1 1 true false false = 0)

// ---- Wave 13: XHCI_CC_GONE propagation in xhciTabletReport, usbSetIdle, xhciBuiltinDevice & usbClsProbe ----
let xhciTextW13 = File.ReadAllText(Path.Combine(repoRoot, "drivers/usb/xhci.fs")).Replace("\r\n", "\n")

check "source sync: xhciHidCtrlAction" (containsBlock "drivers/usb/xhci.fs" """let xhciHidCtrlAction (cc: int) (disconnected: bool) : int =
    if disconnected || cc = XHCI_CC_GONE then XHCI_CC_GONE
    elif cc = CC_SUCCESS || cc = CC_SHORT_PACKET then 1
    elif cc = 6 then 2
    else 0""")

check "source sync: xhciHidBindAllowed" (containsBlock "drivers/usb/xhci.fs" """let xhciHidBindAllowed (kind: int) (protoCc: int) (idleCc: int) (disconnected: bool) : bool =
    if disconnected || protoCc = XHCI_CC_GONE || idleCc = XHCI_CC_GONE then false
    elif kind = 5 then true
    elif kind = 1 || kind = 2 then protoCc = CC_SUCCESS
    else false""")

check "xhci.fs xhciTabletReport and usbSetIdle never discard usbClsResetEp or ignore XHCI_CC_GONE" (
    not (xhciTextW13.Contains("usbClsResetEp hc slot 1 |> ignore")) &&
    not (xhciTextW13.Contains("let finalCc = xhciHubControlResult cc (usbClsResetEp hc slot 1)")) &&
    not (xhciTextW13.Contains("xhciHubControlResult rawProto (usbClsResetEp hc slot 1)")) &&
    not (xhciTextW13.Contains("xhciHubControlResult rawIdle (usbClsResetEp hc slot 1)")) &&
    xhciTextW13.Contains("let action = xhciHidCtrlAction cc (xhciDisconnected hc)") &&
    xhciTextW13.Contains("struct (None, usbEp0CtrlResult hc slot cc = XHCI_CC_GONE)") &&
    xhciTextW13.Contains("let struct (rep, repGone) = xhciTabletReport hc slot ifNum hidReportLength packet") &&
    xhciTextW13.Contains("while not selected && not gone && pos + 2<bytes> <= cfgLen do") &&
    xhciTextW13.Contains("let protoAction = xhciHidCtrlAction rawProto (xhciDisconnected hc)") &&
    xhciTextW13.Contains("elif protoAction = 2 then usbEp0CtrlResult hc slot rawProto") &&
    xhciTextW13.Contains("let idleAction = xhciHidCtrlAction rawIdle (xhciDisconnected hc)") &&
    xhciTextW13.Contains("elif idleAction = 2 then usbEp0CtrlResult hc slot rawIdle") &&
    xhciTextW13.Contains("elif xhciHidBindAllowed kind protoCc idleCc disconnected then") &&
    xhciTextW13.Contains("let setAction = xhciUsbClsProbeAction setcc (xhciDisconnected hc) false"))

check "xhciHidCtrlAction: gone/disconnected aborts, success/short parses, stall resets, others skip" (
    xhciHidCtrlAction XHCI_CC_GONE false = XHCI_CC_GONE &&
    xhciHidCtrlAction XHCI_CC_GONE true = XHCI_CC_GONE &&
    xhciHidCtrlAction CC_SUCCESS true = XHCI_CC_GONE &&
    xhciHidCtrlAction CC_SHORT_PACKET true = XHCI_CC_GONE &&
    xhciHidCtrlAction 6 true = XHCI_CC_GONE &&
    xhciHidCtrlAction 0 true = XHCI_CC_GONE &&
    xhciHidCtrlAction CC_SUCCESS false = 1 &&
    xhciHidCtrlAction CC_SHORT_PACKET false = 1 &&
    xhciHidCtrlAction 6 false = 2 &&
    xhciHidCtrlAction 0 false = 0 &&
    xhciHidCtrlAction 3 false = 0 &&
    xhciHidCtrlAction 4 false = 0)

check "xhciHidBindAllowed: guards disconnect/XHCI_CC_GONE, allows kbd stall-reset survival, rejects unknown kind" (
    xhciHidBindAllowed 1 CC_SUCCESS CC_SUCCESS false &&
    xhciHidBindAllowed 1 CC_SUCCESS 6 false &&
    xhciHidBindAllowed 1 CC_SUCCESS 0 false &&
    not (xhciHidBindAllowed 1 CC_SUCCESS XHCI_CC_GONE false) &&
    not (xhciHidBindAllowed 1 CC_SUCCESS CC_SUCCESS true) &&
    not (xhciHidBindAllowed 1 XHCI_CC_GONE CC_SUCCESS false) &&
    not (xhciHidBindAllowed 1 0 CC_SUCCESS false) &&
    not (xhciHidBindAllowed 1 6 CC_SUCCESS false) &&
    xhciHidBindAllowed 2 CC_SUCCESS CC_SUCCESS false &&
    not (xhciHidBindAllowed 2 XHCI_CC_GONE CC_SUCCESS false) &&
    not (xhciHidBindAllowed 2 CC_SUCCESS XHCI_CC_GONE false) &&
    not (xhciHidBindAllowed 2 CC_SUCCESS CC_SUCCESS true) &&
    not (xhciHidBindAllowed 2 0 CC_SUCCESS false) &&
    xhciHidBindAllowed 5 CC_SUCCESS CC_SUCCESS false &&
    not (xhciHidBindAllowed 5 XHCI_CC_GONE CC_SUCCESS false) &&
    not (xhciHidBindAllowed 5 CC_SUCCESS XHCI_CC_GONE false) &&
    not (xhciHidBindAllowed 5 CC_SUCCESS CC_SUCCESS true) &&
    not (xhciHidBindAllowed 0 CC_SUCCESS CC_SUCCESS false) &&
    not (xhciHidBindAllowed 3 CC_SUCCESS CC_SUCCESS false) &&
    not (xhciHidBindAllowed 4 CC_SUCCESS CC_SUCCESS false) &&
    not (xhciHidBindAllowed -1 CC_SUCCESS CC_SUCCESS false))

check "xhci HID probe composition: stall+reset-gone propagates XHCI_CC_GONE and blocks bind" (
    let resolveIdle rawIdle resetCc disconnected =
        let a = xhciHidCtrlAction rawIdle disconnected
        if a = XHCI_CC_GONE then XHCI_CC_GONE
        elif a = 2 then xhciHubControlResult rawIdle resetCc
        else rawIdle
    let goneAfterStall = resolveIdle 6 XHCI_CC_GONE false
    let okAfterStall = resolveIdle 6 CC_SUCCESS false
    let directGone = resolveIdle XHCI_CC_GONE CC_SUCCESS false
    let stallWhileDisconnected = resolveIdle 6 CC_SUCCESS true
    goneAfterStall = XHCI_CC_GONE &&
    not (xhciHidBindAllowed 1 CC_SUCCESS goneAfterStall false) &&
    okAfterStall = 6 &&
    xhciHidBindAllowed 1 CC_SUCCESS okAfterStall false &&
    directGone = XHCI_CC_GONE &&
    not (xhciHidBindAllowed 1 CC_SUCCESS directGone false) &&
    stallWhileDisconnected = XHCI_CC_GONE &&
    not (xhciHidBindAllowed 1 CC_SUCCESS stallWhileDisconnected true))

// ---- Wave 14: TRB_CONFIGURE_EP, usbClsProbe, xhciProbePort & hub/root sibling-scan XHCI_CC_GONE propagation ----
let xhciTextW14 = File.ReadAllText(Path.Combine(repoRoot, "drivers/usb/xhci.fs")).Replace("\r\n", "\n")

check "source sync: xhciConfigureEpResult" (containsBlock "drivers/usb/xhci.fs" """let xhciConfigureEpResult (cc: int) (disconnected: bool) : int =
    if disconnected || cc = XHCI_CC_GONE then XHCI_CC_GONE
    else cc""")

check "source sync: xhciUsbClsProbeAction" (containsBlock "drivers/usb/xhci.fs" """let xhciUsbClsProbeAction (cc: int) (disconnected: bool) (allowShort: bool) : int =
    if disconnected || cc = XHCI_CC_GONE then XHCI_CC_GONE
    elif cc = CC_SUCCESS || (allowShort && cc = CC_SHORT_PACKET) then 1
    else 0""")

check "xhci.fs W14 configure/hub/probe/scan XHCI_CC_GONE guards" (
    xhciTextW14.Contains("let result = xhciConfigureEpResult cc (xhciDisconnected hc)") &&
    xhciTextW14.Contains("if result = XHCI_CC_GONE then xhciFailSlot hc slot") &&
    xhciTextW14.Contains("let evalRes = xhciConfigureEpResult evalCc (xhciDisconnected hc)") &&
    xhciTextW14.Contains("if evalRes = XHCI_CC_GONE then xhciFailSlot hc slot") &&
    xhciTextW14.Contains("let cfgCc = xhciConfigureBuiltin hc slot cfg cfgLen ep kptrNull 3 ports ttt") &&
    xhciTextW14.Contains("if portPowerGone || xhciDisconnected hc then") &&
    xhciTextW14.Contains("let cfgEpCc = xhciConfigureBuiltin hc slot cfg cfgLen inDesc outDesc (if kind = 3 then 2 else 3) 0 0") &&
    xhciTextW14.Contains("let hAction = xhciUsbClsProbeAction hcc (xhciDisconnected hc) true") &&
    xhciTextW14.Contains("let ccAction = xhciUsbClsProbeAction cc (xhciDisconnected hc) true") &&
    xhciTextW14.Contains("let setAction = xhciUsbClsProbeAction setcc (xhciDisconnected hc) false") &&
    xhciTextW14.Contains("if probe = XHCI_CC_GONE then XHCI_CC_GONE") &&
    xhciTextW14.Contains("let probeCc = xhciProbePort hc slot port speed") &&
    xhciTextW14.Contains("if probeCc = XHCI_CC_GONE then XHCI_CC_GONE else xhciStatusOrGone hc slot") &&
    xhciTextW14.Contains("if probeCc = XHCI_CC_GONE then XHCI_CC_GONE else xhciStatusOrGone hc child") &&
    xhciTextW14.Contains("if not gone && xhciScanRoot hc true port = XHCI_CC_GONE then gone <- true") &&
    xhciTextW14.Contains("if not rootGone && xhciScanRoot hc false port = XHCI_CC_GONE then rootGone <- true") &&
    xhciTextW14.Contains("if xhciDisconnected hc then rootGone <- true") &&
    xhciTextW14.Contains("if addrCc = XHCI_CC_GONE || xhciDisconnected hc then") &&
    xhciTextW14.Contains("if xhciDisconnected hc || (xhciDevice hc slot).failed <> 0 then"))

check "xhci.fs W14 xhciConfigureHub publishes hub state only after port power and delay" (
    let idxPower = xhciTextW14.IndexOf("let mutable portPowerGone = false")
    let idxWait = xhciTextW14.IndexOf("xhciWaitMs (max powerDelay 100L<ms>)")
    let idxPublish = xhciTextW14.IndexOf("hc.hubDebounce.[slot] <- debounce")
    idxPower > 0 && idxWait > idxPower && idxPublish > idxWait)

check "xhci.fs W14 xhciBuiltinDevice commits MSC state only after xhciMedia succeeds without disconnect" (
    let idxMedia = xhciTextW14.IndexOf("let media = xhciMedia hc slot")
    let idxCheck = xhciTextW14.IndexOf("if xhciDisconnected hc || (xhciDevice hc slot).failed <> 0 then", idxMedia)
    let idxCommit = xhciTextW14.IndexOf("hc.mscSlot <- slot", idxMedia)
    idxMedia > 0 && idxCheck > idxMedia && idxCommit > idxCheck)

check "xhciConfigureEpResult: gone/disconnected returns XHCI_CC_GONE, otherwise preserves cc" (
    xhciConfigureEpResult XHCI_CC_GONE false = XHCI_CC_GONE &&
    xhciConfigureEpResult XHCI_CC_GONE true = XHCI_CC_GONE &&
    xhciConfigureEpResult CC_SUCCESS true = XHCI_CC_GONE &&
    xhciConfigureEpResult 0 true = XHCI_CC_GONE &&
    xhciConfigureEpResult 6 true = XHCI_CC_GONE &&
    xhciConfigureEpResult 17 true = XHCI_CC_GONE &&
    xhciConfigureEpResult CC_SUCCESS false = CC_SUCCESS &&
    xhciConfigureEpResult 0 false = 0 &&
    xhciConfigureEpResult 6 false = 6 &&
    xhciConfigureEpResult 17 false = 17)

check "xhciUsbClsProbeAction: handles gone/disconnect, allowShort, and non-gone errors" (
    xhciUsbClsProbeAction XHCI_CC_GONE false true = XHCI_CC_GONE &&
    xhciUsbClsProbeAction XHCI_CC_GONE false false = XHCI_CC_GONE &&
    xhciUsbClsProbeAction XHCI_CC_GONE true true = XHCI_CC_GONE &&
    xhciUsbClsProbeAction CC_SUCCESS true true = XHCI_CC_GONE &&
    xhciUsbClsProbeAction CC_SUCCESS true false = XHCI_CC_GONE &&
    xhciUsbClsProbeAction CC_SHORT_PACKET true true = XHCI_CC_GONE &&
    xhciUsbClsProbeAction 0 true true = XHCI_CC_GONE &&
    xhciUsbClsProbeAction 6 true false = XHCI_CC_GONE &&
    xhciUsbClsProbeAction CC_SUCCESS false true = 1 &&
    xhciUsbClsProbeAction CC_SUCCESS false false = 1 &&
    xhciUsbClsProbeAction CC_SHORT_PACKET false true = 1 &&
    xhciUsbClsProbeAction CC_SHORT_PACKET false false = 0 &&
    xhciUsbClsProbeAction 0 false true = 0 &&
    xhciUsbClsProbeAction 6 false false = 0 &&
    xhciUsbClsProbeAction 4 false true = 0)

check "xhci W14 composition: usbClsProbe gone skips builtin probe and stops sibling port scan" (
    let simulateProbe cls probeRes builtinRes disconnected =
        let probe = if cls = 9 then 0 else probeRes
        if probe = XHCI_CC_GONE then struct (XHCI_CC_GONE, false)
        elif probe = 0 then struct (builtinRes, true)
        elif disconnected then struct (XHCI_CC_GONE, false)
        else struct (CC_SUCCESS, false)
    let simulateScan (results: int[]) =
        let mutable gone = false
        let mutable visited = 0
        for r in results do
            if not gone then
                visited <- visited + 1
                if r = XHCI_CC_GONE then gone <- true
        struct (gone, visited)
    simulateProbe 0 XHCI_CC_GONE CC_SUCCESS false = struct (XHCI_CC_GONE, false) &&
    simulateProbe 0 0 XHCI_CC_GONE false = struct (XHCI_CC_GONE, true) &&
    simulateProbe 0 1 CC_SUCCESS true = struct (XHCI_CC_GONE, false) &&
    simulateProbe 0 1 CC_SUCCESS false = struct (CC_SUCCESS, false) &&
    simulateProbe 9 XHCI_CC_GONE CC_SUCCESS false = struct (CC_SUCCESS, true) &&
    simulateScan [| CC_SUCCESS; XHCI_CC_GONE; CC_SUCCESS; CC_SUCCESS |] = struct (true, 2) &&
    simulateScan [| 0; CC_SUCCESS; 0 |] = struct (false, 3))

// ---- Wave 15: stateful disconnect/stall simulation matching W13/W14 drivers/usb/xhci.fs invariants ----
type private SimState =
    { mutable SlotFailed: bool
      mutable HidBound: bool
      mutable HidKind: int
      mutable MscReady: bool
      mutable HubReady: bool
      mutable Claimed: bool
      mutable AllocCount: int
      mutable FreeCount: int
      mutable Ep0Resets: int }

let private newSimState () =
    { SlotFailed = false; HidBound = false; HidKind = 0; MscReady = false
      HubReady = false; Claimed = false; AllocCount = 0; FreeCount = 0; Ep0Resets = 0 }

let private simBuiltin (st: SimState) (kind: int) (setCfgCc: int) (setCfgDisc: bool)
                       (reportCc: int) (reportDisc: bool) (reportResetCc: int) (reportValid: bool)
                       (cfgEpCc: int) (cfgEpDisc: bool)
                       (protoCc: int) (protoDisc: bool) (protoResetCc: int)
                       (idleCc: int) (idleDisc: bool) (idleResetCc: int) (postDisc: bool) : int =
    let mutable configured = false
    let mutable gone = false
    let mutable selected = true
    let mutable hasTablet = false
    if kind = 5 then
        // Tablet: SET_CONFIGURATION before GET_DESCRIPTOR(HID_REPORT)
        if setCfgCc = XHCI_CC_GONE || setCfgDisc then
            gone <- true
            st.SlotFailed <- true
        else
            configured <- (setCfgCc = CC_SUCCESS)
        if not gone && configured then
            let action = xhciHidCtrlAction reportCc reportDisc
            if action = XHCI_CC_GONE then
                st.SlotFailed <- true
                gone <- true
            elif action = 1 then
                hasTablet <- reportValid
                if not reportValid then selected <- false
            elif action = 2 then
                st.Ep0Resets <- st.Ep0Resets + 1
                let finalCc = xhciHubControlResult reportCc reportResetCc
                if finalCc = XHCI_CC_GONE || reportDisc then
                    st.SlotFailed <- true
                    gone <- true
                else
                    selected <- false
            else
                selected <- false
        else
            selected <- false
    if gone then XHCI_CC_GONE
    elif not selected then 0
    else
        let cfgOk =
            if configured then true
            elif setCfgCc = XHCI_CC_GONE || setCfgDisc then
                gone <- true
                st.SlotFailed <- true
                false
            else setCfgCc = CC_SUCCESS
        if gone then XHCI_CC_GONE
        elif not cfgOk then 0
        else
            let cfgEpRes = xhciConfigureEpResult cfgEpCc cfgEpDisc
            if cfgEpRes = XHCI_CC_GONE then
                st.SlotFailed <- true
                XHCI_CC_GONE
            elif cfgEpRes <> CC_SUCCESS then 0
            elif kind = 4 then
                st.HubReady <- true
                CC_SUCCESS
            elif kind = 3 then
                if postDisc || st.SlotFailed then
                    st.SlotFailed <- true
                    XHCI_CC_GONE
                else
                    st.MscReady <- true
                    CC_SUCCESS
            else
                let effProto =
                    if kind = 5 then CC_SUCCESS
                    else
                        let protoAct = xhciHidCtrlAction protoCc protoDisc
                        if protoAct = XHCI_CC_GONE then XHCI_CC_GONE
                        elif protoAct = 2 then
                            st.Ep0Resets <- st.Ep0Resets + 1
                            xhciHubControlResult protoCc protoResetCc
                        else protoCc
                let effIdle =
                    if kind = 1 && effProto = CC_SUCCESS && not protoDisc then
                        let idleAct = xhciHidCtrlAction idleCc idleDisc
                        if idleAct = XHCI_CC_GONE then XHCI_CC_GONE
                        elif idleAct = 2 then
                            st.Ep0Resets <- st.Ep0Resets + 1
                            xhciHubControlResult idleCc idleResetCc
                        else idleCc
                    else CC_SUCCESS
                let disc = postDisc || protoDisc || (kind = 1 && effProto = CC_SUCCESS && idleDisc)
                if disc || effProto = XHCI_CC_GONE || effIdle = XHCI_CC_GONE then
                    st.SlotFailed <- true
                    XHCI_CC_GONE
                elif xhciHidBindAllowed kind effProto effIdle disc && (kind <> 5 || hasTablet) then
                    st.HidBound <- true
                    st.HidKind <- kind
                    CC_SUCCESS
                else 0

let private simClsProbe (st: SimState) (hdrCc: int) (hdrDisc: bool) (cfgLen: int)
                        (cfgCc: int) (cfgDisc: bool) (matched: bool)
                        (setCfgCc: int) (setCfgDisc: bool) : int =
    st.AllocCount <- st.AllocCount + 1
    let hAction = xhciUsbClsProbeAction hdrCc hdrDisc true
    if hAction <> 1 || cfgLen < 9 then
        st.FreeCount <- st.FreeCount + 1
        if hAction = XHCI_CC_GONE then
            st.SlotFailed <- true
            XHCI_CC_GONE
        else 0
    else
        let ccAction = xhciUsbClsProbeAction cfgCc cfgDisc true
        if ccAction = XHCI_CC_GONE then
            st.FreeCount <- st.FreeCount + 1
            st.SlotFailed <- true
            XHCI_CC_GONE
        elif ccAction <> 1 || not matched then
            st.FreeCount <- st.FreeCount + 1
            0
        else
            let setAction = xhciUsbClsProbeAction setCfgCc setCfgDisc false
            if setAction <> 1 then
                st.FreeCount <- st.FreeCount + 1
                if setAction = XHCI_CC_GONE then
                    st.SlotFailed <- true
                    XHCI_CC_GONE
                else 0
            else
                st.Claimed <- true
                1

check "w15 sim: tablet report fetch disconnect, stall+reset-gone, stall+reset-ok, and controller gone" (
    let s1 = newSimState ()
    let r1 = simBuiltin s1 5 CC_SUCCESS false XHCI_CC_GONE false CC_SUCCESS true CC_SUCCESS false CC_SUCCESS false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let s2 = newSimState ()
    let r2 = simBuiltin s2 5 CC_SUCCESS false CC_SUCCESS true CC_SUCCESS true CC_SUCCESS false CC_SUCCESS false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let s3 = newSimState ()
    let r3 = simBuiltin s3 5 CC_SUCCESS false 6 false XHCI_CC_GONE true CC_SUCCESS false CC_SUCCESS false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let s4 = newSimState ()
    let r4 = simBuiltin s4 5 CC_SUCCESS false 6 false CC_SUCCESS true CC_SUCCESS false CC_SUCCESS false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let s5 = newSimState ()
    let r5 = simBuiltin s5 5 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS true CC_SUCCESS false CC_SUCCESS false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let s6 = newSimState ()
    let r6 = simBuiltin s6 5 CC_SUCCESS false CC_SHORT_PACKET false CC_SUCCESS true CC_SUCCESS false CC_SUCCESS false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    r1 = XHCI_CC_GONE && s1.SlotFailed && not s1.HidBound &&
    r2 = XHCI_CC_GONE && s2.SlotFailed && not s2.HidBound &&
    r3 = XHCI_CC_GONE && s3.SlotFailed && not s3.HidBound && s3.Ep0Resets = 1 &&
    r4 = 0 && not s4.SlotFailed && not s4.HidBound && s4.Ep0Resets = 1 &&
    r5 = CC_SUCCESS && not s5.SlotFailed && s5.HidBound && s5.HidKind = 5 &&
    r6 = CC_SUCCESS && not s6.SlotFailed && s6.HidBound && s6.HidKind = 5)

check "w15 sim: SET_IDLE disconnect, stall+reset-gone, stall+reset-ok, and controller gone" (
    let s1 = newSimState ()
    let r1 = simBuiltin s1 1 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS XHCI_CC_GONE false CC_SUCCESS false
    let s2 = newSimState ()
    let r2 = simBuiltin s2 1 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS CC_SUCCESS true CC_SUCCESS false
    let s3 = newSimState ()
    let r3 = simBuiltin s3 1 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS 6 false XHCI_CC_GONE false
    let s4 = newSimState ()
    let r4 = simBuiltin s4 1 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS 6 false CC_SUCCESS false
    r1 = XHCI_CC_GONE && s1.SlotFailed && not s1.HidBound &&
    r2 = XHCI_CC_GONE && s2.SlotFailed && not s2.HidBound &&
    r3 = XHCI_CC_GONE && s3.SlotFailed && not s3.HidBound && s3.Ep0Resets = 1 &&
    r4 = CC_SUCCESS && not s4.SlotFailed && s4.HidBound && s4.HidKind = 1 && s4.Ep0Resets = 1)

check "w16 sim: SET_PROTOCOL disconnect, stall+reset-ok, stall+reset-gone, post-reset disconnect, and short packet" (
    let s1 = newSimState ()
    let r1 = simBuiltin s1 1 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false XHCI_CC_GONE false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let s2 = newSimState ()
    let r2 = simBuiltin s2 2 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS true CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let s3 = newSimState ()
    let r3 = simBuiltin s3 1 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false 6 false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let s4 = newSimState ()
    let r4 = simBuiltin s4 2 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false 6 false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let s5 = newSimState ()
    let r5 = simBuiltin s5 1 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false 6 false XHCI_CC_GONE CC_SUCCESS false CC_SUCCESS false
    let s6 = newSimState ()
    let r6 = simBuiltin s6 2 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false 6 false XHCI_CC_GONE CC_SUCCESS false CC_SUCCESS false
    let s7 = newSimState ()
    let r7 = simBuiltin s7 1 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false 6 true CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let s8 = newSimState ()
    let r8 = simBuiltin s8 1 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false 6 false CC_SUCCESS CC_SUCCESS false CC_SUCCESS true
    let s9 = newSimState ()
    let r9 = simBuiltin s9 1 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SHORT_PACKET false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let s10 = newSimState ()
    let r10 = simBuiltin s10 2 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    r1 = XHCI_CC_GONE && s1.SlotFailed && not s1.HidBound && s1.Ep0Resets = 0 &&
    r2 = XHCI_CC_GONE && s2.SlotFailed && not s2.HidBound && s2.Ep0Resets = 0 &&
    r3 = 0 && not s3.SlotFailed && not s3.HidBound && s3.Ep0Resets = 1 &&
    r4 = 0 && not s4.SlotFailed && not s4.HidBound && s4.Ep0Resets = 1 &&
    r5 = XHCI_CC_GONE && s5.SlotFailed && not s5.HidBound && s5.Ep0Resets = 1 &&
    r6 = XHCI_CC_GONE && s6.SlotFailed && not s6.HidBound && s6.Ep0Resets = 1 &&
    r7 = XHCI_CC_GONE && s7.SlotFailed && not s7.HidBound && s7.Ep0Resets = 0 &&
    r8 = XHCI_CC_GONE && s8.SlotFailed && not s8.HidBound && s8.Ep0Resets = 1 &&
    r9 = 0 && not s9.SlotFailed && not s9.HidBound && s9.Ep0Resets = 0 &&
    r10 = CC_SUCCESS && not s10.SlotFailed && s10.HidBound && s10.HidKind = 2 && s10.Ep0Resets = 0)

check "w15 sim: SET_CONFIGURATION disconnect across tablet, keyboard, mouse, MSC, hub, and usbClsProbe" (
    let sTab = newSimState ()
    let rTab = simBuiltin sTab 5 XHCI_CC_GONE false CC_SUCCESS false CC_SUCCESS true CC_SUCCESS false CC_SUCCESS false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let sKbd = newSimState ()
    let rKbd = simBuiltin sKbd 1 CC_SUCCESS true CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let sMsc = newSimState ()
    let rMsc = simBuiltin sMsc 3 XHCI_CC_GONE false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let sMscPost = newSimState ()
    let rMscPost = simBuiltin sMscPost 3 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false CC_SUCCESS CC_SUCCESS false CC_SUCCESS true
    let sHub = newSimState ()
    let rHub = simBuiltin sHub 4 CC_SUCCESS false CC_SUCCESS false CC_SUCCESS false XHCI_CC_GONE false CC_SUCCESS false CC_SUCCESS CC_SUCCESS false CC_SUCCESS false
    let p1 = newSimState ()
    let pr1 = simClsProbe p1 XHCI_CC_GONE false 32 CC_SUCCESS false true CC_SUCCESS false
    let p2 = newSimState ()
    let pr2 = simClsProbe p2 CC_SUCCESS false 32 CC_SUCCESS true true CC_SUCCESS false
    let p3 = newSimState ()
    let pr3 = simClsProbe p3 CC_SUCCESS false 32 CC_SUCCESS false true XHCI_CC_GONE false
    let p4 = newSimState ()
    let pr4 = simClsProbe p4 CC_SUCCESS false 32 CC_SUCCESS false true CC_SUCCESS true
    let p5 = newSimState ()
    let pr5 = simClsProbe p5 CC_SUCCESS false 32 CC_SUCCESS false true CC_SHORT_PACKET false
    let p6 = newSimState ()
    let pr6 = simClsProbe p6 CC_SUCCESS false 32 CC_SUCCESS false true CC_SUCCESS false
    rTab = XHCI_CC_GONE && sTab.SlotFailed && not sTab.HidBound &&
    rKbd = XHCI_CC_GONE && sKbd.SlotFailed && not sKbd.HidBound &&
    rMsc = XHCI_CC_GONE && sMsc.SlotFailed && not sMsc.MscReady &&
    rMscPost = XHCI_CC_GONE && sMscPost.SlotFailed && not sMscPost.MscReady &&
    rHub = XHCI_CC_GONE && sHub.SlotFailed && not sHub.HubReady &&
    pr1 = XHCI_CC_GONE && p1.SlotFailed && not p1.Claimed && p1.AllocCount = p1.FreeCount &&
    pr2 = XHCI_CC_GONE && p2.SlotFailed && not p2.Claimed && p2.AllocCount = p2.FreeCount &&
    pr3 = XHCI_CC_GONE && p3.SlotFailed && not p3.Claimed && p3.AllocCount = p3.FreeCount &&
    pr4 = XHCI_CC_GONE && p4.SlotFailed && not p4.Claimed && p4.AllocCount = p4.FreeCount &&
    pr5 = 0 && not p5.SlotFailed && not p5.Claimed && p5.AllocCount = p5.FreeCount &&
    pr6 = 1 && not p6.SlotFailed && p6.Claimed && p6.AllocCount = 1 && p6.FreeCount = 0)

// ---- Wave 17: uniform xhciDisconnected re-check after EP0 stall reset across hub/class control paths ----
check "w17 sim: EP0 stall reset re-checks xhciDisconnected after non-gone reset in usbClsCtrl/usbClsServe/usbHubControl" (
    let resolveEp0Stall (st: SimState) (cc: int) (resetCc: int) (postResetDisc: bool) : int =
        if cc = 6 then
            st.Ep0Resets <- st.Ep0Resets + 1
            let finalCc = xhciHubControlResult cc resetCc
            if finalCc = XHCI_CC_GONE || postResetDisc then
                st.SlotFailed <- true
                XHCI_CC_GONE
            else finalCc
        else cc
    let s1 = newSimState ()
    let r1 = resolveEp0Stall s1 6 CC_SUCCESS true
    let s2 = newSimState ()
    let r2 = resolveEp0Stall s2 6 6 true
    let s3 = newSimState ()
    let r3 = resolveEp0Stall s3 6 XHCI_CC_GONE false
    let s4 = newSimState ()
    let r4 = resolveEp0Stall s4 6 CC_SUCCESS false
    let s5 = newSimState ()
    let r5 = resolveEp0Stall s5 CC_SUCCESS CC_SUCCESS true
    // usbClsServe restore skipped when post-reset disconnect flips cc2 to XHCI_CC_GONE
    let s6 = newSimState ()
    let cc2 = resolveEp0Stall s6 6 CC_SUCCESS true
    let restored = cc2 <> XHCI_CC_GONE && not true
    // usbClsCtrl status returns USB_EGONE when post-reset disconnect flips cc to XHCI_CC_GONE
    let status1 = xhciEpCmdStatus r1 (r1 = XHCI_CC_GONE)
    r1 = XHCI_CC_GONE && s1.SlotFailed && s1.Ep0Resets = 1 && status1 = USB_EGONE &&
    r2 = XHCI_CC_GONE && s2.SlotFailed && s2.Ep0Resets = 1 &&
    r3 = XHCI_CC_GONE && s3.SlotFailed && s3.Ep0Resets = 1 &&
    r4 = 6 && not s4.SlotFailed && s4.Ep0Resets = 1 &&
    r5 = CC_SUCCESS && not s5.SlotFailed && s5.Ep0Resets = 0 &&
    cc2 = XHCI_CC_GONE && not restored)

// ---- Wave 18: usbClsSetDequeue CC_SUCCESS disconnect race, unified usbEp0CtrlResult, and hub non-stall disconnect ----
check "w18 source sync: usbClsSetDequeue re-checks xhciDisconnected even on CC_SUCCESS" (
    containsBlock "drivers/usb/xhci.fs" """        if cc = CC_SUCCESS && dci >= 2 then
            let at = usbCeIf key
            kWr32 hc.usbCeTable at (kRd32 hc.usbCeTable at &&& ~~~usbCeNeedsDequeue)
        if cc = XHCI_CC_GONE || xhciDisconnected hc then
            xhciFailSlot hc slot
            XHCI_CC_GONE
        else cc""")

check "w18 sim: usbClsSetDequeue/usbClsResetEp never return CC_SUCCESS across disconnect race" (
    let simSetDequeue (st: SimState) (dci: int) (needsDeq: bool ref) (cmdCc: int) (postDisc: bool) : int =
        if dci >= 2 then needsDeq.Value <- true
        if cmdCc = CC_SUCCESS && dci >= 2 then needsDeq.Value <- false
        if cmdCc = XHCI_CC_GONE || postDisc then
            st.SlotFailed <- true
            XHCI_CC_GONE
        else cmdCc
    let simResetEp (st: SimState) (dci: int) (needsDeq: bool ref) (resetCc: int) (deqCc: int) (postDeqDisc: bool) : int =
        if dci >= 2 then needsDeq.Value <- true
        if resetCc <> CC_SUCCESS then
            if resetCc = XHCI_CC_GONE then
                st.SlotFailed <- true
                XHCI_CC_GONE
            else resetCc
        else simSetDequeue st dci needsDeq deqCc postDeqDisc
    // Non-EP0 CC_SUCCESS with post-command disconnect: clears needsDequeue, fails slot, returns XHCI_CC_GONE
    let s1 = newSimState ()
    let d1 = ref true
    let r1 = simSetDequeue s1 2 d1 CC_SUCCESS true
    // EP0 (dci = 1) CC_SUCCESS with post-command disconnect: fails slot, returns XHCI_CC_GONE
    let s2 = newSimState ()
    let d2 = ref false
    let r2 = simSetDequeue s2 1 d2 CC_SUCCESS true
    // usbClsResetEp on EP0 across post-SetDequeue disconnect race returns XHCI_CC_GONE
    let s3 = newSimState ()
    let d3 = ref false
    let r3 = simResetEp s3 1 d3 CC_SUCCESS CC_SUCCESS true
    // Normal CC_SUCCESS clears needsDequeue and succeeds
    let s4 = newSimState ()
    let d4 = ref true
    let r4 = simResetEp s4 3 d4 CC_SUCCESS CC_SUCCESS false
    // Non-success non-disconnect preserves error and leaves needsDequeue set
    let s5 = newSimState ()
    let d5 = ref true
    let r5 = simSetDequeue s5 2 d5 4 false
    // Non-success with disconnect fails slot and returns XHCI_CC_GONE while leaving needsDequeue set
    let s6 = newSimState ()
    let d6 = ref true
    let r6 = simSetDequeue s6 2 d6 4 true
    r1 = XHCI_CC_GONE && s1.SlotFailed && not d1.Value &&
    r2 = XHCI_CC_GONE && s2.SlotFailed && not d2.Value &&
    r3 = XHCI_CC_GONE && s3.SlotFailed &&
    r4 = CC_SUCCESS && not s4.SlotFailed && not d4.Value &&
    r5 = 4 && not s5.SlotFailed && d5.Value &&
    r6 = XHCI_CC_GONE && s6.SlotFailed && d6.Value)

check "w18 sim: usbEp0CtrlResult handles non-stall and stall disconnect uniformly for usbHubControl/PortStatus/Service" (
    let simEp0Ctrl (st: SimState) (cc: int) (resetCc: int) (postDisc: bool) : int =
        let finalCc =
            if cc = 6 then
                st.Ep0Resets <- st.Ep0Resets + 1
                xhciHubControlResult cc resetCc
            else cc
        if finalCc = XHCI_CC_GONE || postDisc then
            st.SlotFailed <- true
            XHCI_CC_GONE
        else finalCc
    let simPortStatus (st: SimState) (cc: int) (resetCc: int) (postDisc: bool) (bufVal: int) =
        let res = simEp0Ctrl st cc resetCc postDisc
        if res = CC_SUCCESS then struct (res, bufVal)
        else struct (res, -1)
    let simHubSvc (st: SimState) (getCc: int) (getDisc: bool) (clrCc: int) (clrDisc: bool) =
        let mutable gone = false
        let hubCc = simEp0Ctrl st getCc CC_SUCCESS getDisc
        if hubCc = XHCI_CC_GONE then gone <- true
        elif hubCc = CC_SUCCESS then
            if simEp0Ctrl st clrCc CC_SUCCESS clrDisc = XHCI_CC_GONE then gone <- true
        gone
    // Non-stall CC_SUCCESS with post-transfer disconnect in usbHubPortStatusCc returns (XHCI_CC_GONE, -1)
    let s1 = newSimState ()
    let struct (p1Cc, p1Val) = simPortStatus s1 CC_SUCCESS CC_SUCCESS true 0x0101
    // Non-stall error (e.g. 4 / timeout 0) with post-transfer disconnect returns XHCI_CC_GONE
    let s2 = newSimState ()
    let struct (p2Cc, p2Val) = simPortStatus s2 4 CC_SUCCESS true 0x0101
    let s3 = newSimState ()
    let struct (p3Cc, p3Val) = simPortStatus s3 0 CC_SUCCESS true 0x0101
    // Non-stall CC_SUCCESS without disconnect returns buffer status
    let s4 = newSimState ()
    let struct (p4Cc, p4Val) = simPortStatus s4 CC_SUCCESS CC_SUCCESS false 0x0103
    // usbHubService bails with gone=true on non-stall GET_STATUS disconnect
    let s5 = newSimState ()
    let g5 = simHubSvc s5 CC_SUCCESS true CC_SUCCESS false
    // usbHubService bails with gone=true on non-stall CLEAR_HUB_FEATURE disconnect
    let s6 = newSimState ()
    let g6 = simHubSvc s6 CC_SUCCESS false CC_SUCCESS true
    // usbHubService stays alive when both succeed without disconnect
    let s7 = newSimState ()
    let g7 = simHubSvc s7 CC_SUCCESS false CC_SUCCESS false
    // Stall with reset-ok + post-reset disconnect fails slot and returns XHCI_CC_GONE
    let s8 = newSimState ()
    let r8 = simEp0Ctrl s8 6 CC_SUCCESS true
    // Stall with reset-ok and no disconnect preserves 6 without failing slot
    let s9 = newSimState ()
    let r9 = simEp0Ctrl s9 6 CC_SUCCESS false
    p1Cc = XHCI_CC_GONE && p1Val = -1 && s1.SlotFailed && s1.Ep0Resets = 0 &&
    p2Cc = XHCI_CC_GONE && p2Val = -1 && s2.SlotFailed && s2.Ep0Resets = 0 &&
    p3Cc = XHCI_CC_GONE && p3Val = -1 && s3.SlotFailed && s3.Ep0Resets = 0 &&
    p4Cc = CC_SUCCESS && p4Val = 0x0103 && not s4.SlotFailed && s4.Ep0Resets = 0 &&
    g5 && s5.SlotFailed &&
    g6 && s6.SlotFailed &&
    not g7 && not s7.SlotFailed &&
    r8 = XHCI_CC_GONE && s8.SlotFailed && s8.Ep0Resets = 1 &&
    r9 = 6 && not s9.SlotFailed && s9.Ep0Resets = 1)

// ---- Wave 19: SET_INTERFACE CC_SUCCESS disconnect guard, unified HID usbEp0CtrlResult, and hub reset-timeout disconnect ----
check "w19 source sync: usbClsServe SET_INTERFACE CC_SUCCESS re-checks xhciDisconnected before committing altOff" (
    containsBlock "drivers/usb/xhci.fs" """            let mutable cc2 = xhciControlXfer hc slot 1 11 alt ifnum 0 kptrNull 0
            if cc2 = CC_SUCCESS then
                if xhciDisconnected hc then
                    xhciFailSlot hc slot
                    cc2 <- XHCI_CC_GONE
                else kWr8 hc.usbCeTable altOff alt
            else
                cc2 <- usbEp0CtrlResult hc slot cc2""")

check "w19 source sync: xhciTabletReport and xhciBuiltinDevice unify EP0 stall reset onto usbEp0CtrlResult" (
    let xhciTextW19 = File.ReadAllText(Path.Combine(repoRoot, "drivers/usb/xhci.fs")).Replace("\r\n", "\n")
    let hubCtrlResCalls =
        xhciTextW19.Split('\n')
        |> Array.filter (fun l -> l.Contains("xhciHubControlResult ") && not (l.TrimStart().StartsWith("let xhciHubControlResult ")))
    hubCtrlResCalls.Length = 1 &&
    hubCtrlResCalls.[0].Trim() = "let finalCc = if cc = 6 then xhciHubControlResult cc (usbClsResetEp hc slot 1) else cc" &&
    containsBlock "drivers/usb/xhci.fs" """        elif action = 2 then
            struct (None, usbEp0CtrlResult hc slot cc = XHCI_CC_GONE)""" &&
    containsBlock "drivers/usb/xhci.fs" """                                    if protoAction = XHCI_CC_GONE then XHCI_CC_GONE
                                    elif protoAction = 2 then usbEp0CtrlResult hc slot rawProto
                                    else rawProto""" &&
    containsBlock "drivers/usb/xhci.fs" """                                    if idleAction = XHCI_CC_GONE then XHCI_CC_GONE
                                    elif idleAction = 2 then usbEp0CtrlResult hc slot rawIdle
                                    else rawIdle""")

check "w19 source sync: usbHubFinishPort reset-timeout exit propagates XHCI_CC_GONE on disconnect" (
    containsBlock "drivers/usb/xhci.fs" """                                if probeCc = XHCI_CC_GONE then XHCI_CC_GONE else xhciStatusOrGone hc slot
                            else xhciStatusOrGone hc slot
                else xhciStatusOrGone hc slot
    else xhciStatusOrGone hc slot""")

check "w19 sim: usbClsServe SET_INTERFACE CC_SUCCESS skips altOff commit and fails slot on disconnect" (
    let simSetIf (st: SimState) (altState: int ref) (previous: int) (alt: int) (xferCc: int) (postDisc: bool) (resetCc: int) (postResetDisc: bool) =
        let mutable cc2 = xferCc
        let mutable restored = false
        if cc2 = CC_SUCCESS then
            if postDisc then
                st.SlotFailed <- true
                cc2 <- XHCI_CC_GONE
            else altState.Value <- alt
        else
            let finalCc =
                if cc2 = 6 then
                    st.Ep0Resets <- st.Ep0Resets + 1
                    xhciHubControlResult cc2 resetCc
                else cc2
            if finalCc = XHCI_CC_GONE || (if cc2 = 6 then postResetDisc else postDisc) then
                st.SlotFailed <- true
                cc2 <- XHCI_CC_GONE
            else
                cc2 <- finalCc
                restored <- true
                altState.Value <- previous
        struct (cc2, restored)
    // CC_SUCCESS with post-transfer disconnect: never commits alt, fails slot, returns XHCI_CC_GONE
    let s1 = newSimState ()
    let a1 = ref 0
    let struct (r1, rest1) = simSetIf s1 a1 0 2 CC_SUCCESS true CC_SUCCESS false
    // CC_SUCCESS without disconnect: commits alt, slot stays healthy
    let s2 = newSimState ()
    let a2 = ref 0
    let struct (r2, rest2) = simSetIf s2 a2 0 2 CC_SUCCESS false CC_SUCCESS false
    // Stall with reset-ok + post-reset disconnect: fails slot, does not restore or commit alt
    let s3 = newSimState ()
    let a3 = ref 1
    let struct (r3, rest3) = simSetIf s3 a3 1 3 6 false CC_SUCCESS true
    // Stall with reset-ok and no disconnect: restores previous alt without failing slot
    let s4 = newSimState ()
    let a4 = ref 1
    let struct (r4, rest4) = simSetIf s4 a4 1 3 6 false CC_SUCCESS false
    r1 = XHCI_CC_GONE && a1.Value = 0 && s1.SlotFailed && not rest1 &&
    r2 = CC_SUCCESS && a2.Value = 2 && not s2.SlotFailed && not rest2 &&
    r3 = XHCI_CC_GONE && a3.Value = 1 && s3.SlotFailed && s3.Ep0Resets = 1 && not rest3 &&
    r4 = 6 && a4.Value = 1 && not s4.SlotFailed && s4.Ep0Resets = 1 && rest4)

check "w19 sim: unified usbEp0CtrlResult in tablet report, SET_PROTOCOL, and SET_IDLE handles stall+disconnect" (
    let simEp0Ctrl (st: SimState) (cc: int) (resetCc: int) (postDisc: bool) : int =
        let finalCc =
            if cc = 6 then
                st.Ep0Resets <- st.Ep0Resets + 1
                xhciHubControlResult cc resetCc
            else cc
        if finalCc = XHCI_CC_GONE || postDisc then
            st.SlotFailed <- true
            XHCI_CC_GONE
        else finalCc
    let simTablet (st: SimState) (cc: int) (discBefore: bool) (resetCc: int) (discAfterReset: bool) =
        let action = xhciHidCtrlAction cc discBefore
        if action = XHCI_CC_GONE then
            st.SlotFailed <- true
            true
        elif action = 1 then false
        elif action = 2 then simEp0Ctrl st cc resetCc discAfterReset = XHCI_CC_GONE
        else false
    let simHidCtrl (st: SimState) (cc: int) (discBefore: bool) (resetCc: int) (discAfterReset: bool) =
        let action = xhciHidCtrlAction cc discBefore
        if action = XHCI_CC_GONE then XHCI_CC_GONE
        elif action = 2 then simEp0Ctrl st cc resetCc discAfterReset
        else cc
    let s1 = newSimState ()
    let g1 = simTablet s1 6 false CC_SUCCESS true
    let s2 = newSimState ()
    let g2 = simTablet s2 6 false CC_SUCCESS false
    let s3 = newSimState ()
    let g3 = simTablet s3 6 false XHCI_CC_GONE false
    let s4 = newSimState ()
    let p4 = simHidCtrl s4 6 false CC_SUCCESS true
    let s5 = newSimState ()
    let p5 = simHidCtrl s5 6 false CC_SUCCESS false
    let s6 = newSimState ()
    let p6 = simHidCtrl s6 6 false XHCI_CC_GONE false
    g1 && s1.SlotFailed && s1.Ep0Resets = 1 &&
    not g2 && not s2.SlotFailed && s2.Ep0Resets = 1 &&
    g3 && s3.SlotFailed && s3.Ep0Resets = 1 &&
    p4 = XHCI_CC_GONE && s4.SlotFailed && s4.Ep0Resets = 1 &&
    p5 = 6 && not s5.SlotFailed && s5.Ep0Resets = 1 &&
    p6 = XHCI_CC_GONE && s6.SlotFailed && s6.Ep0Resets = 1)

check "w19 sim: usbHubFinishPort reset-timeout exit returns XHCI_CC_GONE on disconnect" (
    let usbPortConnected = 1
    let usbPortEnabled = 2
    let usbCHubConnection = 1 <<< 16
    let usbCHubReset = 1 <<< 20
    let enabled = usbPortEnabled ||| usbPortConnected
    let ready = usbCHubReset ||| enabled
    let simFinishAfterReset (resetCc: int) (reset: int) (postTimeoutDisc: bool) : int =
        if resetCc = XHCI_CC_GONE then XHCI_CC_GONE
        elif resetCc = CC_SUCCESS && reset >= 0 && reset &&& (ready ||| usbCHubConnection) = ready then CC_SUCCESS
        else (if postTimeoutDisc then XHCI_CC_GONE else CC_SUCCESS)
    // Timeout with port still connected & reset latch unset, disconnected during wait -> XHCI_CC_GONE
    let r1 = simFinishAfterReset CC_SUCCESS usbPortConnected true
    // Same timeout without disconnect -> CC_SUCCESS
    let r2 = simFinishAfterReset CC_SUCCESS usbPortConnected false
    // Reset failed with non-gone status across disconnect -> XHCI_CC_GONE
    let r3 = simFinishAfterReset 4 0 true
    // Reset completed with connection-change edge across disconnect -> XHCI_CC_GONE
    let r4 = simFinishAfterReset CC_SUCCESS (ready ||| usbCHubConnection) true
    // Reset command itself returned XHCI_CC_GONE -> XHCI_CC_GONE
    let r5 = simFinishAfterReset XHCI_CC_GONE 0 false
    // Reset succeeded cleanly -> CC_SUCCESS
    let r6 = simFinishAfterReset CC_SUCCESS ready false
    r1 = XHCI_CC_GONE && r2 = CC_SUCCESS && r3 = XHCI_CC_GONE &&
    r4 = XHCI_CC_GONE && r5 = XHCI_CC_GONE && r6 = CC_SUCCESS)

// ---- Wave 20: harden remaining unconditional else CC_SUCCESS exits in hub/root enumeration ----
check "w20 source sync: xhciStatusOrGone helper defined cleanly" (
    containsBlock "drivers/usb/xhci.fs" """let private xhciStatusOrGone (hc: Controller) (slot: int) =
    if xhciDisconnected hc then
        xhciFailSlot hc slot
        XHCI_CC_GONE
    else CC_SUCCESS""")

check "w20 source sync: usbHubFinishPort guards resetReqCc error and non-connected/non-vacant exits" (
    containsBlock "drivers/usb/xhci.fs" """        let resetReqCc = usbHubPortFeatureCc hc slot 3 4 port
        if resetReqCc = XHCI_CC_GONE then XHCI_CC_GONE
        elif resetReqCc <> CC_SUCCESS then xhciStatusOrGone hc slot""" &&
    containsBlock "drivers/usb/xhci.fs" """                            else xhciStatusOrGone hc slot
                else xhciStatusOrGone hc slot
    else xhciStatusOrGone hc slot""")

check "w20 source sync: usbHubScanPort guards clearConnCc, removeTree, and statusCc non-gone exits" (
    containsBlock "drivers/usb/xhci.fs" """                        else xhciStatusOrGone hc slot
                else usbHubFinishPort hc slot port status vacant
            else xhciStatusOrGone hc slot
        else xhciStatusOrGone hc slot
    else xhciStatusOrGone hc slot""")

check "w20 source sync: xhciScanRoot guards trailing else exits with xhciStatusOrGone" (
    containsBlock "drivers/usb/xhci.fs" """            elif isOnes32 ps then XHCI_CC_GONE
            else xhciStatusOrGone hc child
        else xhciStatusOrGone hc child
    else xhciStatusOrGone hc child""")

check "w20 sim: usbHubFinishPort resetReqCc error and non-connected/non-vacant exits fail slot on disconnect" (
    let simStatusOrGone (slotFailed: bool ref) (slot: int) (disc: bool) : int =
        if disc then
            if slot > 0 then slotFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let simFinishEntry (slotFailed: bool ref) (slot: int) (clearGone: bool) (shouldReset: bool) (resetReqCc: int) (disc: bool) : int =
        if clearGone then XHCI_CC_GONE
        elif shouldReset then
            if resetReqCc = XHCI_CC_GONE then XHCI_CC_GONE
            elif resetReqCc <> CC_SUCCESS then simStatusOrGone slotFailed slot disc
            else CC_SUCCESS
        else simStatusOrGone slotFailed slot disc
    // resetReqCc non-gone error (e.g. 4 / stall 6) with disconnect fails hub slot and returns XHCI_CC_GONE
    let f1 = ref false
    let r1 = simFinishEntry f1 5 false true 4 true
    let f2 = ref false
    let r2 = simFinishEntry f2 5 false true 6 true
    // resetReqCc non-gone error without disconnect returns CC_SUCCESS without failing slot
    let f3 = ref false
    let r3 = simFinishEntry f3 5 false true 4 false
    // Non-connected / non-vacant / max-depth branch with disconnect fails hub slot and returns XHCI_CC_GONE
    let f4 = ref false
    let r4 = simFinishEntry f4 5 false false CC_SUCCESS true
    // Non-connected / non-vacant branch without disconnect returns CC_SUCCESS without failing slot
    let f5 = ref false
    let r5 = simFinishEntry f5 5 false false CC_SUCCESS false
    // clearGone still returns XHCI_CC_GONE directly
    let f6 = ref false
    let r6 = simFinishEntry f6 5 true false CC_SUCCESS false
    r1 = XHCI_CC_GONE && f1.Value &&
    r2 = XHCI_CC_GONE && f2.Value &&
    r3 = CC_SUCCESS && not f3.Value &&
    r4 = XHCI_CC_GONE && f4.Value &&
    r5 = CC_SUCCESS && not f5.Value &&
    r6 = XHCI_CC_GONE && not f6.Value)

check "w20 sim: usbHubScanPort non-gone exits propagate XHCI_CC_GONE and fail hub slot on disconnect" (
    let simStatusOrGone (slotFailed: bool ref) (slot: int) (disc: bool) : int =
        if disc then
            if slot > 0 then slotFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let simScan (slotFailed: bool ref) (slot: int) (statusCc: int) (status: int) (removeOk: bool) (clearChangesGone: bool) (clearConnCc: int) (disc: bool) : int =
        if statusCc = XHCI_CC_GONE then XHCI_CC_GONE
        elif statusCc = CC_SUCCESS && status >= 0 then
            if removeOk then
                if clearChangesGone then XHCI_CC_GONE
                elif clearConnCc = XHCI_CC_GONE then XHCI_CC_GONE
                elif clearConnCc = CC_SUCCESS then CC_SUCCESS
                else simStatusOrGone slotFailed slot disc
            else simStatusOrGone slotFailed slot disc
        else simStatusOrGone slotFailed slot disc
    // clearConnCc non-gone error + disconnect
    let f1 = ref false
    let r1 = simScan f1 3 CC_SUCCESS 0x0101 true false 4 true
    // clearConnCc non-gone error without disconnect
    let f2 = ref false
    let r2 = simScan f2 3 CC_SUCCESS 0x0101 true false 4 false
    // removeTree failure + disconnect
    let f3 = ref false
    let r3 = simScan f3 3 CC_SUCCESS 0x0101 false false CC_SUCCESS true
    // removeTree failure without disconnect
    let f4 = ref false
    let r4 = simScan f4 3 CC_SUCCESS 0x0101 false false CC_SUCCESS false
    // initial statusCc non-gone error + disconnect
    let f5 = ref false
    let r5 = simScan f5 3 4 -1 true false CC_SUCCESS true
    // initial statusCc CC_SUCCESS with negative status + disconnect
    let f6 = ref false
    let r6 = simScan f6 3 CC_SUCCESS -1 true false CC_SUCCESS true
    // initial statusCc non-gone error without disconnect
    let f7 = ref false
    let r7 = simScan f7 3 4 -1 true false CC_SUCCESS false
    r1 = XHCI_CC_GONE && f1.Value &&
    r2 = CC_SUCCESS && not f2.Value &&
    r3 = XHCI_CC_GONE && f3.Value &&
    r4 = CC_SUCCESS && not f4.Value &&
    r5 = XHCI_CC_GONE && f5.Value &&
    r6 = XHCI_CC_GONE && f6.Value &&
    r7 = CC_SUCCESS && not f7.Value)

check "w20 sim: xhciScanRoot trailing else exits propagate XHCI_CC_GONE and fail nonzero child on disconnect" (
    let simStatusOrGone (childFailed: bool ref) (child: int) (disc: bool) : int =
        if disc then
            if child > 0 then childFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let simRootExit (childFailed: bool ref) (child: int) (removeOk: bool) (doProbe: bool) (disc: bool) : int =
        if removeOk then
            if doProbe then CC_SUCCESS
            else simStatusOrGone childFailed child disc
        else simStatusOrGone childFailed child disc
    // Non-probe exit with active child (child > 0) and disconnect fails child and returns XHCI_CC_GONE
    let f1 = ref false
    let r1 = simRootExit f1 7 true false true
    // Non-probe exit with no child (child = 0) and disconnect returns XHCI_CC_GONE without failing slot 0
    let f2 = ref false
    let r2 = simRootExit f2 0 true false true
    // Non-probe exit with active child without disconnect stays CC_SUCCESS
    let f3 = ref false
    let r3 = simRootExit f3 7 true false false
    // removeTree failure with disconnect fails child and returns XHCI_CC_GONE
    let f4 = ref false
    let r4 = simRootExit f4 7 false false true
    // removeTree failure without disconnect stays CC_SUCCESS
    let f5 = ref false
    let r5 = simRootExit f5 7 false false false
    r1 = XHCI_CC_GONE && f1.Value &&
    r2 = XHCI_CC_GONE && not f2.Value &&
    r3 = CC_SUCCESS && not f3.Value &&
    r4 = XHCI_CC_GONE && f4.Value &&
    r5 = CC_SUCCESS && not f5.Value)

// ---- Wave 21: close remaining hub/root CC_SUCCESS exits and fold usbHubFinishPort onto xhciStatusOrGone ----
check "w21 source sync: usbHubDebounce action=4 fails closed via xhciStatusOrGone" (
    containsBlock "drivers/usb/xhci.fs" """    elif action = 4 then
        kWrDeadline state 0<bytes> deadlineNever
        xhciStatusOrGone hc slot""")

check "w21 source sync: usbHubScanPort debounce-arming exit fails closed via xhciStatusOrGone" (
    containsBlock "drivers/usb/xhci.fs" """                            kWrDeadline debounce sampleOffset (deadlineEarliest (kRdDeadline debounce sampleOffset) firstPortSample)
                            xhciStatusOrGone hc slot
                        else xhciStatusOrGone hc slot""")

check "w21 source sync: xhciScanRoot not-connected and settle-arming exits fail closed via xhciStatusOrGone" (
    containsBlock "drivers/usb/xhci.fs" """        if not connected then
            hc.rootSettle.[port] <- struct (deadlineNever, false)
            xhciStatusOrGone hc child
        elif not boot && (changed || lost || (child = 0 && deadlineIsNever settle)) then
            hc.rootSettle.[port] <- struct (deadlineInMs 100L<ms>, failed || (forceReset && not changed))
            xhciStatusOrGone hc child""")

check "w21 source sync: usbHubFinishPort folds post-recovery and reset-timeout exits onto xhciStatusOrGone" (
    containsBlock "drivers/usb/xhci.fs" """                                if probeCc = XHCI_CC_GONE then XHCI_CC_GONE else xhciStatusOrGone hc slot
                            else xhciStatusOrGone hc slot
                else xhciStatusOrGone hc slot
    else xhciStatusOrGone hc slot""")

check "w21 sim: usbHubDebounce action=4 fails hub slot and returns XHCI_CC_GONE on disconnect" (
    let simStatusOrGone (slotFailed: bool ref) (slot: int) (disc: bool) : int =
        if disc then
            if slot > 0 then slotFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let simDebounce (slotFailed: bool ref) (deadlineCleared: bool ref) (slot: int) (statusOk: bool) (statusGone: bool) (changed: bool) (clearOk: bool) (clearGone: bool) (disc: bool) : int =
        let action = xhciHubDebounceAction false statusOk statusGone changed 1 1 clearOk clearGone false
        if action = 4 then
            deadlineCleared.Value <- true
            simStatusOrGone slotFailed slot disc
        elif action = XHCI_CC_GONE then
            deadlineCleared.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    // Non-gone GET_STATUS error + disconnect -> clears deadline, fails slot, XHCI_CC_GONE
    let f1, c1 = ref false, ref false
    let r1 = simDebounce f1 c1 4 false false false true false true
    // Non-gone GET_STATUS error without disconnect -> clears deadline, slot healthy, CC_SUCCESS
    let f2, c2 = ref false, ref false
    let r2 = simDebounce f2 c2 4 false false false true false false
    // Non-gone CLEAR_FEATURE error + disconnect -> clears deadline, fails slot, XHCI_CC_GONE
    let f3, c3 = ref false, ref false
    let r3 = simDebounce f3 c3 4 true false true false false true
    // Non-gone CLEAR_FEATURE error without disconnect -> clears deadline, slot healthy, CC_SUCCESS
    let f4, c4 = ref false, ref false
    let r4 = simDebounce f4 c4 4 true false true false false false
    r1 = XHCI_CC_GONE && f1.Value && c1.Value &&
    r2 = CC_SUCCESS && not f2.Value && c2.Value &&
    r3 = XHCI_CC_GONE && f3.Value && c3.Value &&
    r4 = CC_SUCCESS && not f4.Value && c4.Value)

check "w21 sim: usbHubScanPort debounce-arming exit fails hub slot on disconnect" (
    let simStatusOrGone (slotFailed: bool ref) (slot: int) (disc: bool) : int =
        if disc then
            if slot > 0 then slotFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let simArm (slotFailed: bool ref) (armed: bool ref) (slot: int) (clearConnCc: int) (disc: bool) : int =
        if clearConnCc = XHCI_CC_GONE then XHCI_CC_GONE
        elif clearConnCc = CC_SUCCESS then
            armed.Value <- true
            simStatusOrGone slotFailed slot disc
        else simStatusOrGone slotFailed slot disc
    // clearConnCc = CC_SUCCESS with post-clear disconnect -> fails hub slot and returns XHCI_CC_GONE
    let f1, a1 = ref false, ref false
    let r1 = simArm f1 a1 6 CC_SUCCESS true
    // clearConnCc = CC_SUCCESS without disconnect -> stays CC_SUCCESS, hub slot healthy
    let f2, a2 = ref false, ref false
    let r2 = simArm f2 a2 6 CC_SUCCESS false
    r1 = XHCI_CC_GONE && f1.Value && a1.Value &&
    r2 = CC_SUCCESS && not f2.Value && a2.Value)

check "w21 sim: xhciScanRoot not-connected and settle-arming exits fail nonzero child on disconnect" (
    let simStatusOrGone (childFailed: bool ref) (child: int) (disc: bool) : int =
        if disc then
            if child > 0 then childFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let simRootEarly (childFailed: bool ref) (settleArmed: bool ref) (child: int) (connected: bool) (boot: bool) (armSettle: bool) (disc: bool) : int =
        if not connected then
            settleArmed.Value <- false
            simStatusOrGone childFailed child disc
        elif not boot && armSettle then
            settleArmed.Value <- true
            simStatusOrGone childFailed child disc
        else CC_SUCCESS
    // not connected after removeTree (child > 0) + disconnect -> fails child, XHCI_CC_GONE
    let f1, s1 = ref false, ref true
    let r1 = simRootEarly f1 s1 7 false false false true
    // not connected (child = 0) + disconnect -> returns XHCI_CC_GONE without failing slot 0
    let f2, s2 = ref false, ref true
    let r2 = simRootEarly f2 s2 0 false false false true
    // not connected without disconnect -> CC_SUCCESS
    let f3, s3 = ref false, ref true
    let r3 = simRootEarly f3 s3 7 false false false false
    // settle-arming (child > 0) + disconnect -> fails child, XHCI_CC_GONE
    let f4, s4 = ref false, ref false
    let r4 = simRootEarly f4 s4 7 true false true true
    // settle-arming (child = 0) + disconnect -> returns XHCI_CC_GONE without failing slot 0
    let f5, s5 = ref false, ref false
    let r5 = simRootEarly f5 s5 0 true false true true
    // settle-arming without disconnect -> CC_SUCCESS
    let f6, s6 = ref false, ref false
    let r6 = simRootEarly f6 s6 0 true false true false
    r1 = XHCI_CC_GONE && f1.Value && not s1.Value &&
    r2 = XHCI_CC_GONE && not f2.Value && not s2.Value &&
    r3 = CC_SUCCESS && not f3.Value && not s3.Value &&
    r4 = XHCI_CC_GONE && f4.Value && s4.Value &&
    r5 = XHCI_CC_GONE && not f5.Value && s5.Value &&
    r6 = CC_SUCCESS && not f6.Value && s6.Value)

check "w21 sim: usbHubFinishPort post-recovery and reset-timeout exits fail hub slot immediately on disconnect" (
    let usbPortConnected = 1
    let usbPortEnabled = 2
    let usbCHubConnection = 1 <<< 16
    let usbCHubReset = 1 <<< 20
    let enabled = usbPortEnabled ||| usbPortConnected
    let ready = usbCHubReset ||| enabled
    let simStatusOrGone (slotFailed: bool ref) (slot: int) (disc: bool) : int =
        if disc then
            if slot > 0 then slotFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let simFinishPostReset (slotFailed: bool ref) (slot: int) (resetCc: int) (reset: int) (recCc: int) (recovered: int) (disc: bool) : int =
        if resetCc = XHCI_CC_GONE then XHCI_CC_GONE
        elif resetCc = CC_SUCCESS && reset >= 0 && reset &&& (ready ||| usbCHubConnection) = ready then
            if recCc = XHCI_CC_GONE then XHCI_CC_GONE
            elif recCc = CC_SUCCESS && recovered >= 0 && recovered &&& (usbCHubConnection ||| enabled) = enabled then CC_SUCCESS
            else simStatusOrGone slotFailed slot disc
        else simStatusOrGone slotFailed slot disc
    // Reset timeout + disconnect -> fails hub slot immediately, XHCI_CC_GONE
    let f1 = ref false
    let r1 = simFinishPostReset f1 5 CC_SUCCESS usbPortConnected CC_SUCCESS 0 true
    // Reset timeout without disconnect -> CC_SUCCESS, hub slot healthy
    let f2 = ref false
    let r2 = simFinishPostReset f2 5 CC_SUCCESS usbPortConnected CC_SUCCESS 0 false
    // Post-recovery non-gone error + disconnect -> fails hub slot immediately, XHCI_CC_GONE
    let f3 = ref false
    let r3 = simFinishPostReset f3 5 CC_SUCCESS ready 4 -1 true
    // Post-recovery port dropped + disconnect -> fails hub slot immediately, XHCI_CC_GONE
    let f4 = ref false
    let r4 = simFinishPostReset f4 5 CC_SUCCESS ready CC_SUCCESS 0 true
    // Post-recovery port dropped without disconnect -> CC_SUCCESS, hub slot healthy
    let f5 = ref false
    let r5 = simFinishPostReset f5 5 CC_SUCCESS ready CC_SUCCESS 0 false
    // Clean recovery -> CC_SUCCESS, hub slot healthy
    let f6 = ref false
    let r6 = simFinishPostReset f6 5 CC_SUCCESS ready CC_SUCCESS enabled false
    r1 = XHCI_CC_GONE && f1.Value &&
    r2 = CC_SUCCESS && not f2.Value &&
    r3 = XHCI_CC_GONE && f3.Value &&
    r4 = XHCI_CC_GONE && f4.Value &&
    r5 = CC_SUCCESS && not f5.Value &&
    r6 = CC_SUCCESS && not f6.Value)

// ---- Wave 22: fold remaining hub/root probeCc and isOnes32 disconnect exits onto xhciStatusOrGone ----
check "w22 source sync: usbHubFinishPort folds probeCc exit onto xhciStatusOrGone" (
    containsBlock "drivers/usb/xhci.fs" """                                let probeCc = xhciProbePort hc slot port speed
                                if probeCc = XHCI_CC_GONE then XHCI_CC_GONE else xhciStatusOrGone hc slot
                            else xhciStatusOrGone hc slot
                else xhciStatusOrGone hc slot
    else xhciStatusOrGone hc slot""")

check "w22 source sync: xhciScanRoot folds probeCc, recovered, and ps exits onto xhciStatusOrGone" (
    containsBlock "drivers/usb/xhci.fs" """                    if speed > 0 && xhciPortReady recovered 0 then
                        let probeCc = xhciProbePort hc 0 port speed
                        if probeCc = XHCI_CC_GONE then XHCI_CC_GONE else xhciStatusOrGone hc child
                    elif isOnes32 recovered then XHCI_CC_GONE
                    else xhciStatusOrGone hc child
                elif isOnes32 ps then XHCI_CC_GONE
                else xhciStatusOrGone hc child
            elif isOnes32 ps then XHCI_CC_GONE
            else xhciStatusOrGone hc child
        else xhciStatusOrGone hc child
    else xhciStatusOrGone hc child""")

check "w22 source sync: no inline probeCc/isOnes32 xhciDisconnected CC_SUCCESS exits remain in hub/root scan" (
    not (xhciTextW14.Contains("if probeCc = XHCI_CC_GONE || xhciDisconnected hc then XHCI_CC_GONE else CC_SUCCESS")) &&
    not (xhciTextW14.Contains("elif isOnes32 recovered || xhciDisconnected hc then XHCI_CC_GONE")) &&
    not (xhciTextW14.Contains("elif isOnes32 ps || xhciDisconnected hc then XHCI_CC_GONE")))

check "w22 sim: usbHubFinishPort probeCc exit fails hub slot on disconnect and preserves XHCI_CC_GONE" (
    let simStatusOrGone (slotFailed: bool ref) (slot: int) (disc: bool) : int =
        if disc then
            if slot > 0 then slotFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let simFinishProbe (slotFailed: bool ref) (slot: int) (probeCc: int) (disc: bool) : int =
        if probeCc = XHCI_CC_GONE then XHCI_CC_GONE
        else simStatusOrGone slotFailed slot disc
    // probeCc = XHCI_CC_GONE -> preserves XHCI_CC_GONE without re-failing hub slot
    let f1 = ref false
    let r1 = simFinishProbe f1 5 XHCI_CC_GONE false
    // probeCc = CC_SUCCESS + disconnect -> fails hub slot immediately, XHCI_CC_GONE
    let f2 = ref false
    let r2 = simFinishProbe f2 5 CC_SUCCESS true
    // probeCc = CC_SUCCESS without disconnect -> CC_SUCCESS, hub slot healthy
    let f3 = ref false
    let r3 = simFinishProbe f3 5 CC_SUCCESS false
    // probeCc = 0 (non-gone failure) + disconnect -> fails hub slot immediately, XHCI_CC_GONE
    let f4 = ref false
    let r4 = simFinishProbe f4 5 0 true
    // probeCc = 0 without disconnect -> CC_SUCCESS, hub slot healthy
    let f5 = ref false
    let r5 = simFinishProbe f5 5 0 false
    r1 = XHCI_CC_GONE && not f1.Value &&
    r2 = XHCI_CC_GONE && f2.Value &&
    r3 = CC_SUCCESS && not f3.Value &&
    r4 = XHCI_CC_GONE && f4.Value &&
    r5 = CC_SUCCESS && not f5.Value)

check "w22 sim: xhciScanRoot probeCc, recovered, and ps exits propagate XHCI_CC_GONE and fold through xhciStatusOrGone" (
    let simStatusOrGone (childFailed: bool ref) (statusCalls: int ref) (child: int) (disc: bool) : int =
        statusCalls.Value <- statusCalls.Value + 1
        if disc then
            if child > 0 then childFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let simRootReset (childFailed: bool ref) (statusCalls: int ref) (child: int) (action: int) (ps: int) (psReady: bool) (recovered: int) (recReady: bool) (speed: int) (probeCc: int) (disc: bool) : int =
        if action >= 0 then
            if psReady then
                if speed > 0 && recReady then
                    if probeCc = XHCI_CC_GONE then XHCI_CC_GONE
                    else simStatusOrGone childFailed statusCalls child disc
                elif isOnes32 recovered then XHCI_CC_GONE
                else simStatusOrGone childFailed statusCalls child disc
            elif isOnes32 ps then XHCI_CC_GONE
            else simStatusOrGone childFailed statusCalls child disc
        elif isOnes32 ps then XHCI_CC_GONE
        else simStatusOrGone childFailed statusCalls child disc
    // action < 0, isOnes32 ps -> XHCI_CC_GONE fast-fail (no xhciStatusOrGone)
    let f1, c1 = ref false, ref 0
    let r1 = simRootReset f1 c1 0 -1 -1 false 0 false 0 0 false
    // action < 0, valid ps, disconnect -> xhciStatusOrGone fails nonzero child, leaves slot 0 untouched
    let f2, c2 = ref false, ref 0
    let r2 = simRootReset f2 c2 7 -1 0 false 0 false 0 0 true
    let f2z, c2z = ref false, ref 0
    let r2z = simRootReset f2z c2z 0 -1 0 false 0 false 0 0 true
    // action < 0, valid ps, healthy -> CC_SUCCESS
    let f3, c3 = ref false, ref 0
    let r3 = simRootReset f3 c3 0 -1 0 false 0 false 0 0 false
    // action >= 0, not ready, isOnes32 ps -> XHCI_CC_GONE fast-fail
    let f4, c4 = ref false, ref 0
    let r4 = simRootReset f4 c4 0 1 -1 false 0 false 0 0 false
    // action >= 0, not ready, valid ps, disconnect -> xhciStatusOrGone
    let f5, c5 = ref false, ref 0
    let r5 = simRootReset f5 c5 7 1 1 false 0 false 0 0 true
    // action >= 0, ready, recovered not ready, isOnes32 recovered -> XHCI_CC_GONE fast-fail
    let f6, c6 = ref false, ref 0
    let r6 = simRootReset f6 c6 0 1 1 true -1 false 0 0 false
    // action >= 0, ready, recovered not ready, valid recovered, disconnect -> xhciStatusOrGone
    let f7, c7 = ref false, ref 0
    let r7 = simRootReset f7 c7 7 1 1 true 1 false 0 0 true
    // action >= 0, ready, recovered not ready, valid recovered, healthy -> CC_SUCCESS
    let f8, c8 = ref false, ref 0
    let r8 = simRootReset f8 c8 0 1 1 true 1 false 0 0 false
    // action >= 0, ready, recovered ready, probeCc = XHCI_CC_GONE -> XHCI_CC_GONE fast-fail
    let f9, c9 = ref false, ref 0
    let r9 = simRootReset f9 c9 0 1 1 true 1 true 3 XHCI_CC_GONE false
    // action >= 0, ready, recovered ready, probeCc = CC_SUCCESS, disconnect -> xhciStatusOrGone
    let f10, c10 = ref false, ref 0
    let r10 = simRootReset f10 c10 7 1 1 true 1 true 3 CC_SUCCESS true
    let f10z, c10z = ref false, ref 0
    let r10z = simRootReset f10z c10z 0 1 1 true 1 true 3 CC_SUCCESS true
    // action >= 0, ready, recovered ready, probeCc = 0, disconnect -> xhciStatusOrGone
    let f11, c11 = ref false, ref 0
    let r11 = simRootReset f11 c11 7 1 1 true 1 true 3 0 true
    // action >= 0, ready, recovered ready, probeCc = CC_SUCCESS, healthy -> CC_SUCCESS
    let f12, c12 = ref false, ref 0
    let r12 = simRootReset f12 c12 0 1 1 true 1 true 3 CC_SUCCESS false
    r1 = XHCI_CC_GONE && not f1.Value && c1.Value = 0 &&
    r2 = XHCI_CC_GONE && f2.Value && c2.Value = 1 &&
    r2z = XHCI_CC_GONE && not f2z.Value && c2z.Value = 1 &&
    r3 = CC_SUCCESS && not f3.Value && c3.Value = 1 &&
    r4 = XHCI_CC_GONE && not f4.Value && c4.Value = 0 &&
    r5 = XHCI_CC_GONE && f5.Value && c5.Value = 1 &&
    r6 = XHCI_CC_GONE && not f6.Value && c6.Value = 0 &&
    r7 = XHCI_CC_GONE && f7.Value && c7.Value = 1 &&
    r8 = CC_SUCCESS && not f8.Value && c8.Value = 1 &&
    r9 = XHCI_CC_GONE && not f9.Value && c9.Value = 0 &&
    r10 = XHCI_CC_GONE && f10.Value && c10.Value = 1 &&
    r10z = XHCI_CC_GONE && not f10z.Value && c10z.Value = 1 &&
    r11 = XHCI_CC_GONE && f11.Value && c11.Value = 1 &&
    r12 = CC_SUCCESS && not f12.Value && c12.Value = 1)

// ---- Wave 23: close remaining hub/probe else-CC_SUCCESS and bare-CC_SUCCESS disconnect exits ----
check "w23 source sync: xhciProbePort fails slot on descriptor-fail disconnect and folds trailing exit onto xhciStatusOrGone" (
    containsBlock "drivers/usb/xhci.fs" """    elif not (xhciDeviceDescriptor hc slot) then
        if (xhciDevice hc slot).failed <> 0 then XHCI_CC_GONE
        elif xhciDisconnected hc then
            xhciFailSlot hc slot
            XHCI_CC_GONE
        else 0
    else
        let cls = kRd8 hc.xhciDescBuf 4<bytes>
        let probe = if cls = USB_CLASS_HUB then 0 else usbClsProbe hc slot
        if probe = XHCI_CC_GONE then XHCI_CC_GONE
        elif probe = 0 then xhciBuiltinDevice hc slot cls
        else xhciStatusOrGone hc slot""")

check "w23 source sync: usbHubClearPortChanges fails closed via xhciStatusOrGone" (
    containsBlock "drivers/usb/xhci.fs" """    for feature = 17 to 20 do
        if not gone && status &&& (1 <<< feature) <> 0 then
            if usbHubPortFeatureCc hc slot 1 feature port = XHCI_CC_GONE then gone <- true
    if gone then XHCI_CC_GONE else xhciStatusOrGone hc slot""")

check "w23 source sync: usbHubDebounce folds action=3, action=1, and else exits onto xhciStatusOrGone" (
    containsBlock "drivers/usb/xhci.fs" """    if action = 3 then
        // Don't consume any late change; a new indication can start a fresh
        // debounce window, but this one cannot authorize a reset.
        kWrDeadline state 0<bytes> deadlineNever
        putS "[USB] Hub debounce timeout slot="
        putd slot
        putS " port="
        putd port
        nl ()
        xhciStatusOrGone hc slot
    elif action = XHCI_CC_GONE then
        kWrDeadline state 0<bytes> deadlineNever
        XHCI_CC_GONE
    elif action = 4 then
        kWrDeadline state 0<bytes> deadlineNever
        xhciStatusOrGone hc slot
    elif action = 1 then
        kWr32 state 24<bytes> level
        kWrDeadline state 16<bytes> (deadlineInMs 100L<ms>)
        kWrDeadline state 0<bytes> (deadlineEarliest debounceCutoff (deadlineInMs 25L<ms>))
        xhciStatusOrGone hc slot
    elif action = 2 then
        kWrDeadline state 0<bytes> deadlineNever
        usbHubFinishPort hc slot port status true
    else
        kWrDeadline state 0<bytes> (deadlineEarliest debounceCutoff (deadlineInMs 25L<ms>))
        xhciStatusOrGone hc slot""")

check "w23 source sync: usbHubScanPort folds active-debounce exit onto xhciStatusOrGone" (
    containsBlock "drivers/usb/xhci.fs" """                        else xhciStatusOrGone hc slot
                else usbHubFinishPort hc slot port status vacant
            else xhciStatusOrGone hc slot
        else xhciStatusOrGone hc slot
    else xhciStatusOrGone hc slot""")

check "w23 source sync: only provably non-masking else CC_SUCCESS sites remain in drivers/usb/xhci.fs" (
    let hits =
        xhciTextW14.Split('\n')
        |> Array.choose (fun line ->
            if line.Contains("else CC_SUCCESS") then Some (line.Trim()) else None)
    hits.Length = 4 &&
    hits.[0] = "else CC_SUCCESS" && // xhciStatusOrGone definition
    hits.[1] = "else CC_SUCCESS" && // xhciBuiltinDevice idleCc (immediately checked by let disconnected)
    hits.[2] = "else CC_SUCCESS" && // usbHubDebounce clearCc (ignored when cutoffPassed || not changed)
    hits.[3] = "let clearConnCc = if changed then usbHubPortFeatureCc hc slot 1 16 port else CC_SUCCESS" &&
    not (xhciTextW14.Contains("if gone then XHCI_CC_GONE else CC_SUCCESS")) &&
    containsBlock "drivers/usb/xhci.fs" """    let clearCc =
        if not cutoffPassed && changed then usbHubPortFeatureCc hc slot 1 16 port
        else CC_SUCCESS""" &&
    containsBlock "drivers/usb/xhci.fs" """                            let disconnected = xhciDisconnected hc
                            if disconnected || protoCc = XHCI_CC_GONE || idleCc = XHCI_CC_GONE then""")

check "w23 sim: xhciProbePort descriptor-fail and trailing probe exits fail slot on disconnect" (
    let simStatusOrGone (slotFailed: bool ref) (slot: int) (disc: bool) : int =
        if disc then
            if slot > 0 then slotFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let simProbe (slotFailed: bool ref) (slot: int) (descOk: bool) (probe: int) (builtinCc: int) (disc: bool) : int =
        if slot = 0 then
            if disc then XHCI_CC_GONE else 0
        elif not descOk then
            if slotFailed.Value then XHCI_CC_GONE
            elif disc then
                slotFailed.Value <- true
                XHCI_CC_GONE
            else 0
        else
            if probe = XHCI_CC_GONE then XHCI_CC_GONE
            elif probe = 0 then builtinCc
            else simStatusOrGone slotFailed slot disc
    // slot = 0, disconnect -> XHCI_CC_GONE (no slot to fail)
    let f0 = ref false
    let r0 = simProbe f0 0 false 0 0 true
    // descOk = false, not yet failed, disconnect -> fails slot, XHCI_CC_GONE
    let f1 = ref false
    let r1 = simProbe f1 4 false 0 0 true
    // descOk = false, already failed, healthy -> XHCI_CC_GONE
    let f2 = ref true
    let r2 = simProbe f2 4 false 0 0 false
    // descOk = false, not failed, healthy -> 0
    let f3 = ref false
    let r3 = simProbe f3 4 false 0 0 false
    // probe = XHCI_CC_GONE -> fast-fail preserves XHCI_CC_GONE
    let f4 = ref false
    let r4 = simProbe f4 4 true XHCI_CC_GONE 0 false
    // probe = 1 (claimed), disconnect -> xhciStatusOrGone fails slot, XHCI_CC_GONE
    let f5 = ref false
    let r5 = simProbe f5 4 true 1 0 true
    // probe = 1 (claimed), healthy -> CC_SUCCESS
    let f6 = ref false
    let r6 = simProbe f6 4 true 1 0 false
    r0 = XHCI_CC_GONE && not f0.Value &&
    r1 = XHCI_CC_GONE && f1.Value &&
    r2 = XHCI_CC_GONE && f2.Value &&
    r3 = 0 && not f3.Value &&
    r4 = XHCI_CC_GONE && not f4.Value &&
    r5 = XHCI_CC_GONE && f5.Value &&
    r6 = CC_SUCCESS && not f6.Value)

check "w23 sim: usbHubClearPortChanges fails hub slot on disconnect even with zero change bits" (
    let simStatusOrGone (slotFailed: bool ref) (slot: int) (disc: bool) : int =
        if disc then
            if slot > 0 then slotFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let simClearChanges (slotFailed: bool ref) (slot: int) (status: int) (featCc: int) (disc: bool) : int =
        let mutable gone = false
        for feature = 17 to 20 do
            if not gone && status &&& (1 <<< feature) <> 0 then
                if featCc = XHCI_CC_GONE then gone <- true
        if gone then XHCI_CC_GONE else simStatusOrGone slotFailed slot disc
    // No change bits set, disconnect -> fails hub slot, XHCI_CC_GONE
    let f1 = ref false
    let r1 = simClearChanges f1 3 0 CC_SUCCESS true
    // No change bits set, healthy -> CC_SUCCESS
    let f2 = ref false
    let r2 = simClearChanges f2 3 0 CC_SUCCESS false
    // Change bit cleared, post-loop disconnect -> fails hub slot, XHCI_CC_GONE
    let f3 = ref false
    let r3 = simClearChanges f3 3 (1 <<< 20) CC_SUCCESS true
    // Feature clear returns XHCI_CC_GONE -> fast-fail preserves XHCI_CC_GONE
    let f4 = ref false
    let r4 = simClearChanges f4 3 (1 <<< 20) XHCI_CC_GONE false
    r1 = XHCI_CC_GONE && f1.Value &&
    r2 = CC_SUCCESS && not f2.Value &&
    r3 = XHCI_CC_GONE && f3.Value &&
    r4 = XHCI_CC_GONE && not f4.Value)

check "w23 sim: usbHubDebounce action=3, action=1, and action=0 fail hub slot on disconnect" (
    let simStatusOrGone (slotFailed: bool ref) (slot: int) (disc: bool) : int =
        if disc then
            if slot > 0 then slotFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let simDebounce (slotFailed: bool ref) (slot: int) (cutoffPassed: bool) (changed: bool) (level: int) (prevLevel: int) (clearCc: int) (stablePassed: bool) (disc: bool) : int =
        let effClear = if not cutoffPassed && changed then clearCc else CC_SUCCESS
        let action =
            xhciHubDebounceAction
                cutoffPassed true false changed level prevLevel
                (effClear = CC_SUCCESS) (effClear = XHCI_CC_GONE) stablePassed
        if action = 3 then simStatusOrGone slotFailed slot disc
        elif action = XHCI_CC_GONE then XHCI_CC_GONE
        elif action = 4 then simStatusOrGone slotFailed slot disc
        elif action = 1 then simStatusOrGone slotFailed slot disc
        elif action = 2 then CC_SUCCESS
        else simStatusOrGone slotFailed slot disc
    // action = 3 (cutoff passed, no I/O) + disconnect -> fails hub slot, XHCI_CC_GONE
    let f1 = ref false
    let r1 = simDebounce f1 5 true false 1 1 CC_SUCCESS false true
    // action = 3 (cutoff passed, no I/O) healthy -> CC_SUCCESS
    let f2 = ref false
    let r2 = simDebounce f2 5 true false 1 1 CC_SUCCESS false false
    // action = 1 (changed) + post-clear disconnect -> fails hub slot, XHCI_CC_GONE
    let f3 = ref false
    let r3 = simDebounce f3 5 false true 1 1 CC_SUCCESS false true
    // action = 1 (changed) healthy -> CC_SUCCESS
    let f4 = ref false
    let r4 = simDebounce f4 5 false true 1 1 CC_SUCCESS false false
    // action = 1 (level edge, clearCc not invoked) + disconnect -> fails hub slot, XHCI_CC_GONE
    let f5 = ref false
    let r5 = simDebounce f5 5 false false 1 0 CC_SUCCESS false true
    // action = 0 (waiting, clearCc not invoked) + disconnect -> fails hub slot, XHCI_CC_GONE
    let f6 = ref false
    let r6 = simDebounce f6 5 false false 1 1 CC_SUCCESS false true
    // action = 0 (waiting) healthy -> CC_SUCCESS
    let f7 = ref false
    let r7 = simDebounce f7 5 false false 1 1 CC_SUCCESS false false
    r1 = XHCI_CC_GONE && f1.Value &&
    r2 = CC_SUCCESS && not f2.Value &&
    r3 = XHCI_CC_GONE && f3.Value &&
    r4 = CC_SUCCESS && not f4.Value &&
    r5 = XHCI_CC_GONE && f5.Value &&
    r6 = XHCI_CC_GONE && f6.Value &&
    r7 = CC_SUCCESS && not f7.Value)

check "w23 sim: usbHubScanPort active-debounce exit fails hub slot on disconnect" (
    let simStatusOrGone (slotFailed: bool ref) (slot: int) (disc: bool) : int =
        if disc then
            if slot > 0 then slotFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let simScanDebounce (slotFailed: bool ref) (slot: int) (debounceActive: bool) (changed: bool) (disc: bool) : int =
        if not debounceActive then
            let clearConnCc = if changed then CC_SUCCESS else CC_SUCCESS
            if clearConnCc = XHCI_CC_GONE then XHCI_CC_GONE
            elif clearConnCc = CC_SUCCESS then simStatusOrGone slotFailed slot disc
            else simStatusOrGone slotFailed slot disc
        else simStatusOrGone slotFailed slot disc
    // Debounce already active (no I/O) + disconnect -> fails hub slot, XHCI_CC_GONE
    let f1 = ref false
    let r1 = simScanDebounce f1 6 true false true
    // Debounce already active (no I/O) healthy -> CC_SUCCESS
    let f2 = ref false
    let r2 = simScanDebounce f2 6 true false false
    // Not debouncing, not changed (clearConnCc local default) + disconnect -> still hits xhciStatusOrGone
    let f3 = ref false
    let r3 = simScanDebounce f3 6 false false true
    r1 = XHCI_CC_GONE && f1.Value &&
    r2 = CC_SUCCESS && not f2.Value &&
    r3 = XHCI_CC_GONE && f3.Value)

// ---- Wave 24: harden timeout cleanup, SET_INTERFACE restore, hub re-arm, and class bind on disconnect ----
check "w24 source sync: xhciControlXfer guards EP0 ring validity and post-dequeue disconnect" (
    containsBlock "drivers/usb/xhci.fs" """                let idx = slot * 32 + dci
                let ring = xhciTrGet hc idx 0 * 1<dmabuf>
                if not (dmaBufValid ring) then
                    xhciFailSlot hc slot
                    if xhciDisconnected hc then
                        putS "[XHCI] controller disconnected during control dequeue update\n"
                        XHCI_CC_GONE
                    else cc
                else
                    let deq = ringSlotDma ring 16<bytes> (xhciTrGet hc idx 1)
                    let reset = xhciCommand hc (dmaLo32 deq ||| xhciTrGet hc idx 2) (dmaHi32 deq) 0 TRB_SET_TR_DEQUEUE ((slot <<< 24) ||| (dci <<< 16))
                    if reset <> CC_SUCCESS then
                        if reset = XHCI_CC_GONE || xhciDisconnected hc then
                            xhciFailSlot hc slot
                            putS "[XHCI] controller disconnected during control dequeue update\n"
                            XHCI_CC_GONE
                        else
                            kernelPanic "xhci: control dequeue update failed"
                            cc
                    elif xhciDisconnected hc then
                        xhciFailSlot hc slot
                        putS "[XHCI] controller disconnected during control dequeue update\n"
                        XHCI_CC_GONE
                    else
                        putS "[XHCI] timed-out control endpoint stopped\n"
                        cc""")

check "w24 source sync: usbClsServe propagates XHCI_CC_GONE from SET_INTERFACE restore" (
    containsBlock "drivers/usb/xhci.fs" "                    let restored = usbClsConfigure hc slot ifnum previous\n                    if restored = XHCI_CC_GONE then cc2 <- XHCI_CC_GONE\n                    elif restored <> CC_SUCCESS then\n                        putS \"[USB] failed to restore interface after SET_INTERFACE error\\n\"")

check "w24 source sync: usbHubService re-checks disconnect before arming and guards ring validity" (
    containsBlock "drivers/usb/xhci.fs" """                if xhciDisconnected hc then gone <- true
                kWrDeadline state sampleOffset (if gone then deadlineNever else earliestHubSample)
                if gone then dev.failed <- 1
                elif initPending || changed then usbHubArm hc slot dci bitmap (dev.hubPorts / 8 + 1)
                elif event <> 0 then
                    if xhciDisconnected hc then
                        kWrDeadline state sampleOffset deadlineNever
                        dev.failed <- 1""" &&
    containsBlock "drivers/usb/xhci.fs" """                            let mutable ready = ep.epState = 1 && dmaBufValid ring
                            if ep.epState = 2 && dmaBufValid ring then
                                let resetCc = xhciCommand hc 0 0 0 TRB_RESET_EP flags
                                if resetCc = XHCI_CC_GONE then gone <- true
                                elif resetCc = CC_SUCCESS then
                                    let deq = ringSlotDma ring 16<bytes> (xhciTrGet hc key 1)
                                    let deqCc = xhciCommand hc (dmaLo32 deq ||| xhciTrGet hc key 2) (dmaHi32 deq) 0 TRB_SET_TR_DEQUEUE flags
                                    if deqCc = XHCI_CC_GONE then gone <- true
                                    else ready <- deqCc = CC_SUCCESS && not (xhciDisconnected hc)
                            if ready && not gone then usbHubArm hc slot dci bitmap (dev.hubPorts / 8 + 1)
                            else
                                kWrDeadline state sampleOffset deadlineNever
                                dev.failed <- 1""")

check "w24 source sync: usbMscBulk guards epCtx null and re-checks disconnect on timeout exits" (
    containsBlock "drivers/usb/xhci.fs" """        else
            let epCtx = usbClsEpContext hc slot dci
            if kIsNull epCtx then
                xhciFailSlot hc slot
                if xhciDisconnected hc then
                    putS "[XHCI] controller disconnected during storage timeout cleanup\n"
                    XHCI_CC_GONE
                else cc
            else
                let ep = kStruct<XhciEpCtx> epCtx
                if ep.epState = 1 then
                    let stopped = xhciCommand hc 0 0 0 TRB_STOP_EP ((slot <<< 24) ||| (dci <<< 16))
                    if stopped = XHCI_CC_GONE then
                        xhciFailSlot hc slot
                        putS "[XHCI] controller disconnected during storage stop\n"
                        XHCI_CC_GONE
                    elif stopped <> CC_SUCCESS && ep.epState = 1 then
                        if xhciDisconnected hc then
                            xhciFailSlot hc slot
                            putS "[XHCI] controller disconnected during storage stop\n"
                            XHCI_CC_GONE
                        else
                            kernelPanic "xhci: timed-out storage endpoint did not stop"
                            cc
                    elif xhciDisconnected hc then
                        xhciFailSlot hc slot
                        putS "[XHCI] controller disconnected during storage stop\n"
                        XHCI_CC_GONE
                    else cc
                elif xhciDisconnected hc then
                    xhciFailSlot hc slot
                    putS "[XHCI] controller disconnected during storage timeout cleanup\n"
                    XHCI_CC_GONE
                else cc""")

check "w24 source sync: usbClsBindSlot re-checks disconnect on configure success and before notice" (
    containsBlock "drivers/usb/xhci.fs" """            if cc = CC_SUCCESS && not (xhciDisconnected hc) then usbClsSet hc slot 7 1
            else
                if cc = CC_SUCCESS then xhciFailSlot hc slot
                putS "[USB] class endpoint configuration failed slot="
                putd slot
                putS " cc="
                putd (if cc = CC_SUCCESS then XHCI_CC_GONE else cc)
                nl ()
                usbClsRetire hc slot
        if usbClsGet hc slot 7 = 1 && not (xhciDisconnected hc) && usbClsNotice hc slot 1 then usbClsSet hc slot 7 2""")

check "w24 sim: xhciControlXfer timeout cleanup fails slot on invalid ring or post-dequeue disconnect" (
    let simCtrlCleanup (slotFailed: bool ref) (ringValid: bool) (resetCc: int) (discAfter: bool) : int =
        let cc = XHCI_CC_TIMEOUT
        if not ringValid then
            slotFailed.Value <- true
            if discAfter then XHCI_CC_GONE else cc
        elif resetCc <> CC_SUCCESS then
            if resetCc = XHCI_CC_GONE || discAfter then
                slotFailed.Value <- true
                XHCI_CC_GONE
            else cc
        elif discAfter then
            slotFailed.Value <- true
            XHCI_CC_GONE
        else cc
    let f1 = ref false
    let r1 = simCtrlCleanup f1 false CC_SUCCESS false
    let f2 = ref false
    let r2 = simCtrlCleanup f2 false CC_SUCCESS true
    let f3 = ref false
    let r3 = simCtrlCleanup f3 true CC_SUCCESS true
    let f4 = ref false
    let r4 = simCtrlCleanup f4 true CC_SUCCESS false
    r1 = XHCI_CC_TIMEOUT && f1.Value &&
    r2 = XHCI_CC_GONE && f2.Value &&
    r3 = XHCI_CC_GONE && f3.Value &&
    r4 = XHCI_CC_TIMEOUT && not f4.Value)

check "w24 sim: usbClsServe SET_INTERFACE restore propagates XHCI_CC_GONE" (
    let simRestore (origCc: int) (restoredCc: int) (discNow: bool) : int =
        let mutable cc2 = origCc
        if cc2 <> XHCI_CC_GONE && not discNow then
            if restoredCc = XHCI_CC_GONE then cc2 <- XHCI_CC_GONE
        xhciEpCmdStatus cc2 (cc2 = XHCI_CC_GONE || discNow)
    simRestore 6 XHCI_CC_GONE false = USB_EGONE &&
    simRestore 6 17 false = USB_ESTALL &&
    simRestore 6 CC_SUCCESS false = USB_ESTALL &&
    simRestore 6 CC_SUCCESS true = USB_EGONE)

check "w24 sim: usbHubService fails hub and clears deadline on disconnect before arm or invalid ring" (
    let simHubTail (initOrChanged: bool) (event: int) (epState: int) (ringValid: bool) (resetCc: int) (deqCc: int) (discPreArm: bool) (discPostDeq: bool) =
        let mutable gone = false
        let mutable armed = false
        let mutable failed = false
        let mutable deadlineCleared = false
        if discPreArm then gone <- true
        if gone then
            deadlineCleared <- true
            failed <- true
        elif initOrChanged then
            armed <- true
        elif event <> 0 then
            let mutable ready = epState = 1 && ringValid
            if epState = 2 && ringValid then
                if resetCc = XHCI_CC_GONE then gone <- true
                elif resetCc = CC_SUCCESS then
                    if deqCc = XHCI_CC_GONE then gone <- true
                    else ready <- deqCc = CC_SUCCESS && not discPostDeq
            if ready && not gone then armed <- true
            else
                deadlineCleared <- true
                failed <- true
        struct (armed, failed, deadlineCleared)
    // Pre-arm disconnect (e.g. 0-port hub) -> fails and clears deadline, does not arm
    let s1 = simHubTail true 0 1 true CC_SUCCESS CC_SUCCESS true false
    // Healthy init -> arms
    let s2 = simHubTail true 0 1 true CC_SUCCESS CC_SUCCESS false false
    // epState=1 with invalid ring -> does not arm, fails and clears deadline
    let s3 = simHubTail false 5 1 false CC_SUCCESS CC_SUCCESS false false
    // epState=2, deqCc=CC_SUCCESS, post-deq disconnect -> does not arm, fails and clears deadline
    let s4 = simHubTail false 5 2 true CC_SUCCESS CC_SUCCESS false true
    // epState=2, deqCc=CC_SUCCESS, healthy -> arms
    let s5 = simHubTail false 5 2 true CC_SUCCESS CC_SUCCESS false false
    s1 = struct (false, true, true) &&
    s2 = struct (true, false, false) &&
    s3 = struct (false, true, true) &&
    s4 = struct (false, true, true) &&
    s5 = struct (true, false, false))

check "w24 sim: usbMscBulk timeout cleanup guards null epCtx and post-stop/non-running disconnect" (
    let simMscCleanup (slotFailed: bool ref) (epCtxValid: bool) (epState: int) (stoppedCc: int) (discAfter: bool) : int =
        let cc = XHCI_CC_TIMEOUT
        if not epCtxValid then
            slotFailed.Value <- true
            if discAfter then XHCI_CC_GONE else cc
        elif epState = 1 then
            if stoppedCc = XHCI_CC_GONE then
                slotFailed.Value <- true
                XHCI_CC_GONE
            elif stoppedCc <> CC_SUCCESS then
                if discAfter then
                    slotFailed.Value <- true
                    XHCI_CC_GONE
                else -999 // panic sentinel
            elif discAfter then
                slotFailed.Value <- true
                XHCI_CC_GONE
            else cc
        elif discAfter then
            slotFailed.Value <- true
            XHCI_CC_GONE
        else cc
    let f1 = ref false
    let r1 = simMscCleanup f1 false 1 CC_SUCCESS false
    let f2 = ref false
    let r2 = simMscCleanup f2 false 1 CC_SUCCESS true
    let f3 = ref false
    let r3 = simMscCleanup f3 true 1 CC_SUCCESS true
    let f4 = ref false
    let r4 = simMscCleanup f4 true 1 CC_SUCCESS false
    let f5 = ref false
    let r5 = simMscCleanup f5 true 2 CC_SUCCESS true
    let f6 = ref false
    let r6 = simMscCleanup f6 true 2 CC_SUCCESS false
    r1 = XHCI_CC_TIMEOUT && f1.Value &&
    r2 = XHCI_CC_GONE && f2.Value &&
    r3 = XHCI_CC_GONE && f3.Value &&
    r4 = XHCI_CC_TIMEOUT && not f4.Value &&
    r5 = XHCI_CC_GONE && f5.Value &&
    r6 = XHCI_CC_TIMEOUT && not f6.Value)

check "w24 sim: usbClsBindSlot fails closed on post-configure disconnect and skips notice" (
    let simBind (state0: int) (cfgCc: int) (discAfterCfg: bool) (discBeforeNotice: bool) =
        let mutable st = state0
        let mutable failed = false
        let mutable retired = false
        let mutable noticed = false
        if st = 0 then
            if cfgCc = CC_SUCCESS && not discAfterCfg then st <- 1
            else
                if cfgCc = CC_SUCCESS then failed <- true
                retired <- true
        if st = 1 && not discBeforeNotice then
            noticed <- true
            st <- 2
        struct (st, failed, retired, noticed)
    simBind 0 CC_SUCCESS true false = struct (0, true, true, false) &&
    simBind 0 CC_SUCCESS false true = struct (1, false, false, false) &&
    simBind 0 CC_SUCCESS false false = struct (2, false, false, true) &&
    simBind 1 CC_SUCCESS false true = struct (1, false, false, false) &&
    simBind 1 CC_SUCCESS false false = struct (2, false, false, true))

// ---- Wave 25: AHCI/HDA/NVMe/xHCI disconnect, reset-timeout, leak, and ring/bounds hardening ----
let private hdaCorbRstOk (rp: int) (wantSet: bool) : bool =
    rp <> 0xFFFF && not (isOnes32 rp) && ((rp &&& 0x8000) <> 0) = wantSet

let private hdaSdSrstOk (ctl: int) (wantSet: bool) : bool =
    ctl <> 0xFF && not (isOnes32 ctl) && ((ctl &&& 1) <> 0) = wantSet

check "w25 source sync: ahciPortStart guards CR timeout and disconnect" (
    containsBlock "drivers/storage/ahci.fs" """let ahciPortStart (ps: KPtr) =
    if ahciPortWait ps 0x18<regoff> 0x8000 0 500000L<us> = 0 then 0
    else
        let cmd = portR ps 0x18<regoff>
        if isOnes32 cmd then 0
        else
            portW ps 0x18<regoff> (cmd ||| 0x10 ||| 1)
            1""")

check "w25 source sync: ahciRecover guards PxCMD/PxSCTL disconnect and checks ahciPortStart" (
    containsBlock "drivers/storage/ahci.fs" """    let cmd = portR ps 0x18<regoff>
    let sctl = portR ps 0x2C<regoff>
    if isOnes32 cmd || isOnes32 sctl then false
    else
        portW ps 0x18<regoff> (cmd ||| 0x10)
        let ctl = sctl &&& ~~~0xF""" &&
    containsBlock "drivers/storage/ahci.fs" "        if ready then ahciPortStart ps = 1 else false")

check "w25 source sync: ahciPortInit guards PxCMD disconnect and checks ahciPortStart" (
    containsBlock "drivers/storage/ahci.fs" """        let cmdInit = portR ps 0x18<regoff>
        let identified =
            if isOnes32 cmdInit then
                ahciPortLog ps "controller disconnected during port init\n"
                false""" &&
    containsBlock "drivers/storage/ahci.fs" """                        if ahciPortStart ps = 0 then
                            ahciPortLog ps "port failed to start\n"
                            false""" &&
    containsBlock "drivers/storage/ahci.fs" "            if ahciPortCanStop cmdInit (portR ps 0x18<regoff>) && ahciPortStop ps = 0 then kernelPanic \"AHCI: could not stop unused port\"")

check "w25 source sync: ahciSetupIrq guards GHC disconnect before and after msiProgram" (
    containsBlock "drivers/storage/ahci.fs" """        if isOnes32 (hbaR h 0x04<regoff>) then
            ahciLog h "controller disconnected during IRQ setup\n"
        else
            let w = irqWaitAlloc ()
            if msiProgram b (irqWaitVector w) (rtLapicId ()) then
                let ghc = hbaR h 0x04<regoff>
                if isOnes32 ghc then
                    irqWaitFree w false |> ignore
                    ahciLog h "controller disconnected during IRQ setup\n"
                else
                    pciIntxDisable b
                    ahSet h AH_VEC (int w)
                    if not (isOnes32 (hbaR h 0x08<regoff>)) then hbaW h 0x08<regoff> (-1)
                    hbaW h 0x04<regoff> (ghc ||| 2)""")

check "w25 source sync: ahciInitHba guards CAP/VS/PI disconnect before and after reset" (
    containsBlock "drivers/storage/ahci.fs" """    let cap = hbaR h 0x00<regoff>
    if isOnes32 cap then
        ahciLog h "controller disconnected\n"
        0""" &&
    containsBlock "drivers/storage/ahci.fs" """    let vs = hbaR h 0x10<regoff>
    let pi0 = hbaR h 0x0C<regoff>
    if isOnes32 vs || isOnes32 pi0 then
        ahciLog h "controller disconnected\n"
        0""" &&
    containsBlock "drivers/storage/ahci.fs" """        let pi = hbaR h 0x0C<regoff>
        if isOnes32 pi then
            ahciLog h "controller disconnected after reset\n"
            0""")

check "w25 source sync: ahciPowerRestore guards PxCMD and GHC disconnect" (
    containsBlock "drivers/storage/ahci.fs" """    let pcmd = portR ps 0x18<regoff>
    if isOnes32 pcmd then kernelPanic "AHCI S3 controller disconnected"
    portW ps 0x18<regoff> (pcmd ||| 0x6)""" &&
    containsBlock "drivers/storage/ahci.fs" """    let ghc = hbaR h 0x04<regoff>
    if isOnes32 ghc || isOnes32 (hbaR h 0x08<regoff>) then kernelPanic "AHCI S3 controller disconnected"
    hbaW h 0x08<regoff> (-1)
    hbaW h 0x04<regoff> (ghc ||| 2)""")

check "w25 source sync: hdaCorbRstOk and hdaSetupCorbRirb timeout/disconnect guards" (
    containsBlock "drivers/audio/hda.fs" """let hdaCorbRstOk (rp: int) (wantSet: bool) : bool =
    rp <> 0xFFFF && not (isOnes32 rp) && ((rp &&& 0x8000) <> 0) = wantSet""" &&
    containsBlock "drivers/audio/hda.fs" "        if not (hdaCorbRstOk rp true) then 0" &&
    containsBlock "drivers/audio/hda.fs" "            if not (hdaCorbRstOk rp false) then 0")

check "w25 source sync: hdaSdSrstOk and stStart timeout/disconnect guards" (
    containsBlock "drivers/audio/hda.fs" """let hdaSdSrstOk (ctl: int) (wantSet: bool) : bool =
    ctl <> 0xFF && not (isOnes32 ctl) && ((ctl &&& 1) <> 0) = wantSet""" &&
    containsBlock "drivers/audio/hda.fs" """    if regRd8 b sdCtl = 0xFF then
        stFlushFill d s
        -19""" &&
    containsBlock "drivers/audio/hda.fs" """    if not (hdaSdSrstOk ctl true) then
        stFlushFill d s
        if ctl = 0xFF then -19 else -110""" &&
    containsBlock "drivers/audio/hda.fs" """    if not (hdaSdSrstOk ctl false) then
        stFlushFill d s
        if ctl = 0xFF then -19 else -110""")

check "w25 source sync: hdaWireInterrupt frees IrqWait on msiProgram failure and hdaProc guards hdaIntctl" (
    containsBlock "drivers/audio/hda.fs" """        if msiProgram b (irqWaitVector w) bspLapicId then
            pciIntxDisable b
            WaitIrq w
        else
            irqWaitFree w true |> ignore
            Never""" &&
    containsBlock "drivers/audio/hda.fs" """        if not (isOnes32 (hdaR32 d hdaIntctl)) then
            hdaW32 d hdaIntctl 0xC0000000""")

check "w25 source sync: nvmeSubmit guards bs <= 0 and overflow-safe max transfer check" (
    containsBlock "drivers/storage/nvme.fs" """        let bs = kRd64 p (REQ_AUX * 1<bytes>)
        if bs <= 0L || bs > 2147483647L || not (nvmeIoCountValid cnt (ncGet c NC_MAXB) (int bs)) then ok <- 0""")

check "w25 source sync: usbMscBulk validates ring before single/multi-TRB submit" (
    containsBlock "drivers/usb/xhci.fs" """            let key = slot * 32 + dci
            let ring = usbCeRing hc slot dci
            if not (dmaBufValid ring) then
                xhciFailSlot hc slot
                XHCI_CC_GONE""")

check "w25 pure: hdaCorbRstOk handles assert, deassert, timeout, and disconnect" (
    hdaCorbRstOk 0x8000 true &&
    not (hdaCorbRstOk 0x0000 true) &&
    not (hdaCorbRstOk 0xFFFF true) &&
    not (hdaCorbRstOk -1 true) &&
    hdaCorbRstOk 0x0000 false &&
    hdaCorbRstOk 0x0042 false &&
    not (hdaCorbRstOk 0x8000 false) &&
    not (hdaCorbRstOk 0xFFFF false) &&
    not (hdaCorbRstOk -1 false))

check "w25 pure: hdaSdSrstOk handles assert, deassert, timeout, and disconnect" (
    hdaSdSrstOk 0x01 true &&
    hdaSdSrstOk 0x1F true &&
    not (hdaSdSrstOk 0x00 true) &&
    not (hdaSdSrstOk 0xFF true) &&
    not (hdaSdSrstOk -1 true) &&
    hdaSdSrstOk 0x00 false &&
    hdaSdSrstOk 0x1E false &&
    not (hdaSdSrstOk 0x01 false) &&
    not (hdaSdSrstOk 0xFF false) &&
    not (hdaSdSrstOk -1 false))

check "w25 sim: ahciRecover fails closed on PxCMD/PxSCTL disconnect or failed port start" (
    let simRecover (cmd: int) (sctl: int) (linkOk: bool) (crCleared: bool) (cmdPost: int) =
        if isOnes32 cmd || isOnes32 sctl then struct (false, false)
        else
            let wrote = true
            let started = linkOk && crCleared && not (isOnes32 cmdPost)
            struct (started, wrote)
    simRecover -1 0 true true 0 = struct (false, false) &&
    simRecover 0 -1 true true 0 = struct (false, false) &&
    simRecover 0 0 false true 0 = struct (false, true) &&
    simRecover 0 0 true false 0 = struct (false, true) &&
    simRecover 0 0 true true -1 = struct (false, true) &&
    simRecover 0 0 true true 0x10 = struct (true, true))

check "w25 sim: ahciInitHba fails closed on CAP/VS/PI0/post-reset PI disconnect" (
    let simInit (cap: int) (vs: int) (pi0: int) (resetOk: bool) (pi: int) =
        if isOnes32 cap || isOnes32 vs || isOnes32 pi0 then 0
        elif not resetOk || isOnes32 pi then 0
        else 1
    simInit -1 0x10301 1 true 1 = 0 &&
    simInit 0x80000000 -1 1 true 1 = 0 &&
    simInit 0x80000000 0x10301 -1 true 1 = 0 &&
    simInit 0x80000000 0x10301 1 false 1 = 0 &&
    simInit 0x80000000 0x10301 1 true -1 = 0 &&
    simInit 0x80000000 0x10301 1 true 1 = 1)

check "w25 sim: ahciSetupIrq avoids arming disconnected HBA and retains vector on post-MSI disconnect" (
    // Returns (armedVec, freed, freedQuiesced)
    let simIrq (ghcPre: int) (msiOk: bool) (ghcPost: int) =
        if isOnes32 ghcPre then struct (false, false, false)
        elif not msiOk then struct (false, true, true)
        elif isOnes32 ghcPost then struct (false, true, false)
        else struct (true, false, false)
    simIrq -1 true 0 = struct (false, false, false) &&
    simIrq 0x80000000 false 0 = struct (false, true, true) &&
    simIrq 0x80000000 true -1 = struct (false, true, false) &&
    simIrq 0x80000000 true 0x80000000 = struct (true, false, false))

check "w25 sim: stStart returns -19 on disconnect and -110 on SRST timeout" (
    let simStStart (ctl0: int) (ctlAssert: int) (ctlDeassert: int) =
        if ctl0 = 0xFF then -19
        elif not (hdaSdSrstOk ctlAssert true) then (if ctlAssert = 0xFF then -19 else -110)
        elif not (hdaSdSrstOk ctlDeassert false) then (if ctlDeassert = 0xFF then -19 else -110)
        else 0
    simStStart 0xFF 1 0 = -19 &&
    simStStart 0 0xFF 0 = -19 &&
    simStStart 0 0 0 = -110 &&
    simStStart 0 1 0xFF = -19 &&
    simStStart 0 1 1 = -110 &&
    simStStart 0 1 0 = 0)

check "w25 sim: nvmeSubmit rejects non-positive block size and overflowing counts" (
    let simBounds (maxb: int) (bs: int64) (cnt: int64) =
        not (bs <= 0L || cnt < 1L || cnt > 65536L || cnt > int64 maxb / bs)
    not (simBounds 131072 0L 1L) &&
    not (simBounds 131072 -512L 1L) &&
    not (simBounds 131072 512L 0L) &&
    not (simBounds 131072 512L 65537L) &&
    not (simBounds 131072 4096L 33L) &&
    not (simBounds 131072 (1L <<< 60) 32L) &&
    simBounds 131072 4096L 32L &&
    simBounds 131072 512L 256L)

check "w25 sim: usbMscBulk fails slot with XHCI_CC_GONE on null epCtx or invalid ring" (
    let simMscSubmit (slotFailed: bool ref) (epCtxValid: bool) (ringValid: bool) : int =
        if not epCtxValid || not ringValid then
            slotFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let f1 = ref false
    let r1 = simMscSubmit f1 false true
    let f2 = ref false
    let r2 = simMscSubmit f2 true false
    let f3 = ref false
    let r3 = simMscSubmit f3 true true
    r1 = XHCI_CC_GONE && f1.Value &&
    r2 = XHCI_CC_GONE && f2.Value &&
    r3 = CC_SUCCESS && not f3.Value)

// ---- Wave 26: AHCI sector/S3/COMRESET, NVMe torn-CAP/admin, HDA ring-stop/GCAP, xHCI handoff/cap/EP0 hardening ----
let private ahciLogicalSectorSize (w106: int) (wordsPerSec: int) : int =
    if (w106 &&& 0xC000) = 0x4000 && (w106 &&& 0x1000) <> 0 then
        if wordsPerSec <= 0 || wordsPerSec > 0x3FFFFFFF then 0 else wordsPerSec * 2
    else 512

let private nvmeCapDisconnected (cap: int64) : bool =
    isOnes32 (int cap) || isOnes32 (int (cap >>> 32))

let private hdaRingStopped (ctl: int) : bool =
    ctl <> 0xFF && not (isOnes32 ctl) && (ctl &&& 2) = 0

let private hdaGcapValid (gcap: int) : bool =
    gcap <> 0xFFFF && not (isOnes32 gcap) && ((gcap >>> 8) &&& 0xFF) <> 0

let private xhciCapHeaderValid (capLen: int) (hcsParams1: int) (dbOff: int) (rtsOff: int) : bool =
    let maxSlots = hcsParams1 &&& 0xFF
    let maxPorts = (hcsParams1 >>> 24) &&& 0xFF
    capLen >= 0x20 && maxSlots > 0 && maxPorts > 0 &&
    (dbOff &&& ~~~3) >= capLen && (rtsOff &&& ~~~0x1F) >= capLen

check "w26 source sync: ahciLogicalSectorSize and ahciIdentify" (
    containsBlock "drivers/storage/ahci.fs" """let ahciLogicalSectorSize (w106: int) (wordsPerSec: int) : int =
    if (w106 &&& 0xC000) = 0x4000 && (w106 &&& 0x1000) <> 0 then
        if wordsPerSec <= 0 || wordsPerSec > 0x3FFFFFFF then 0 else wordsPerSec * 2
    else 512""" &&
    containsBlock "drivers/storage/ahci.fs" "            let lss = ahciLogicalSectorSize w106 (kRd32 buf 234<bytes>)")

check "w26 source sync: ahciRecover guards PxSERR write on disconnect" (
    containsBlock "drivers/storage/ahci.fs" "        if not (isOnes32 (portR ps 0x30<regoff>)) then portW ps 0x30<regoff> (-1)")

check "w26 source sync: ahciPowerStart guards CAP and PI disconnect" (
    containsBlock "drivers/storage/ahci.fs" """    let cap = hbaR h 0<regoff>
    if isOnes32 cap then kernelPanic "S3 AHCI controller disconnected"
    ahSet h AH_S64 ((cap >>> 31) &&& 1)""" &&
    containsBlock "drivers/storage/ahci.fs" """    let pi = hbaR h 0x0C<regoff>
    if isOnes32 pi then kernelPanic "S3 AHCI controller disconnected"
    ahSet h AH_PI pi""")

check "w26 source sync: nvmeCapDisconnected used in nvmeIdCtrl and nvmeInitCtrl" (
    containsBlock "drivers/storage/nvme.fs" """let nvmeCapDisconnected (cap: int64) : bool =
    isOnes32 (int cap) || isOnes32 (int (cap >>> 32))""" &&
    containsBlock "drivers/storage/nvme.fs" """        let cap = nvmeR64 c 0
        if nvmeCapDisconnected cap then
            nvmeLog c "controller disconnected during Identify Controller\n"
            0""" &&
    containsBlock "drivers/storage/nvme.fs" """    let cap = nvmeR64 c 0
    if nvmeCapDisconnected cap then
        nvmeLog c "controller disconnected\n"
        0""")

check "w26 source sync: nvmeAdmin short-circuits on CFS or disconnect" (
    containsBlock "drivers/storage/nvme.fs" """let nvmeAdmin (c: KPtr) (opc: int) (nsid: int) (prp1: DmaAddr) (cdw10: int) (cdw11: int) =
    if nvmeCfs c <> 0 then
        ncSet c NC_ADMIN_BAD 1
        -1""")

check "w26 source sync: hdaRingStopped and hdaGcapValid helpers and call sites" (
    containsBlock "drivers/audio/hda.fs" """let hdaRingStopped (ctl: int) : bool =
    ctl <> 0xFF && not (isOnes32 ctl) && (ctl &&& 2) = 0""" &&
    containsBlock "drivers/audio/hda.fs" """let hdaGcapValid (gcap: int) : bool =
    gcap <> 0xFFFF && not (isOnes32 gcap) && ((gcap >>> 8) &&& 0xFF) <> 0""" &&
    containsBlock "drivers/audio/hda.fs" "        if not (hdaRingStopped cctl) || not (hdaRingSizeCapOk (regRd8 d.Bar hdaCorbSize)) then 0" &&
    containsBlock "drivers/audio/hda.fs" "                if not (hdaRingStopped rctl) || not (hdaRingSizeCapOk (regRd8 d.Bar hdaRirbSize)) then\n                    hdaStopEngines d ()\n                    0" &&
    containsBlock "drivers/audio/hda.fs" "            let stopped = hdaRingStopped ctl" &&
    containsBlock "drivers/audio/hda.fs" "    if not (hdaGcapValid gcap) then")

check "w26 source sync: xhciBiosHandoff guards 0xFF wait and all-ones USBLEGCTLSTS" (
    containsBlock "drivers/usb/xhci.fs" """            let mutable owned = regRd8 cap 2<regoff>
            while not (deadlinePassed deadline) && owned <> 0xFF && (owned &&& 1) <> 0 do
                cpuRelax ()
                owned <- regRd8 cap 2<regoff>
            if owned <> 0xFF then""" &&
    containsBlock "drivers/usb/xhci.fs" """                let ctl = regRd32 cap 4<regoff>
                if not (isOnes32 ctl) then
                    let keep = ctl &&& ((7 <<< 1) ||| (0xFF <<< 5) ||| (7 <<< 17))
                    regWr32 cap 4<regoff> (keep ||| (7 <<< 29))""")

check "w26 source sync: xhciCapHeaderValid and xhciInit check" (
    containsBlock "drivers/usb/xhci.fs" """let xhciCapHeaderValid (capLen: int) (hcsParams1: int) (dbOff: int) (rtsOff: int) : bool =
    let maxSlots = hcsParams1 &&& 0xFF
    let maxPorts = (hcsParams1 >>> 24) &&& 0xFF
    capLen >= 0x20 && maxSlots > 0 && maxPorts > 0 &&
    (dbOff &&& ~~~3) >= capLen && (rtsOff &&& ~~~0x1F) >= capLen""" &&
    containsBlock "drivers/usb/xhci.fs" "    if not (xhciCapHeaderValid capLen hcsParams1 dbOff rtsOff) then\n        failwith \"xhci: invalid capability header\"")

check "w26 source sync: xhciControlXfer validates EP0 ring before submit" (
    containsBlock "drivers/usb/xhci.fs" """    let dci = 1
    let ring0 = usbCeRing hc slot dci
    if not (dmaBufValid ring0) then
        xhciFailSlot hc slot
        putS "[XHCI] controller disconnected during control submit\n"
        XHCI_CC_GONE""")

check "w26 pure: ahciLogicalSectorSize rejects overflow and non-positive values" (
    ahciLogicalSectorSize 0 0 = 512 &&
    ahciLogicalSectorSize 0x4000 0 = 512 &&
    ahciLogicalSectorSize 0x5000 256 = 512 &&
    ahciLogicalSectorSize 0x5000 2048 = 4096 &&
    ahciLogicalSectorSize 0x5000 0 = 0 &&
    ahciLogicalSectorSize 0x5000 -1 = 0 &&
    ahciLogicalSectorSize 0x5000 (int 0x80000100u) = 0 &&
    ahciLogicalSectorSize 0x5000 0x40000100 = 0 &&
    ahciLogicalSectorSize 0x5000 0x3FFFFFFF = 0x7FFFFFFE)

check "w26 pure: nvmeCapDisconnected catches full and torn all-ones reads" (
    nvmeCapDisconnected -1L &&
    nvmeCapDisconnected 0x00000000FFFFFFFFL &&
    nvmeCapDisconnected -4294967296L &&
    nvmeCapDisconnected 0x00002001FFFFFFFFL &&
    nvmeCapDisconnected (0xFFFFFFFFL <<< 32 ||| 0x0000003FL) &&
    not (nvmeCapDisconnected 0x00000020000103FFL) &&
    not (nvmeCapDisconnected 0L))

check "w26 pure: hdaRingStopped and hdaGcapValid handle disconnect and invalid values" (
    hdaRingStopped 0x00 &&
    hdaRingStopped 0x01 &&
    not (hdaRingStopped 0x02) &&
    not (hdaRingStopped 0x03) &&
    not (hdaRingStopped 0xFF) &&
    not (hdaRingStopped -1) &&
    not (hdaGcapValid 0xFFFF) &&
    not (hdaGcapValid -1) &&
    not (hdaGcapValid 0x0001) &&
    hdaGcapValid 0x4401 &&
    hdaGcapValid 0x0100 &&
    hdaGcapValid 0x1000)

check "w26 pure: xhciCapHeaderValid rejects short caplen, zero slots/ports, and overlapping offsets" (
    xhciCapHeaderValid 0x40 ((8 <<< 24) ||| 64) 0x2000 0x1000 &&
    xhciCapHeaderValid 0x20 ((1 <<< 24) ||| 1) 0x20 0x20 &&
    not (xhciCapHeaderValid 0x1F ((8 <<< 24) ||| 64) 0x2000 0x1000) &&
    not (xhciCapHeaderValid 0x40 ((8 <<< 24) ||| 0) 0x2000 0x1000) &&
    not (xhciCapHeaderValid 0x40 ((0 <<< 24) ||| 64) 0x2000 0x1000) &&
    not (xhciCapHeaderValid 0x40 ((8 <<< 24) ||| 64) 0x3F 0x1000) &&
    not (xhciCapHeaderValid 0x40 ((8 <<< 24) ||| 64) 0x2000 0x3F) &&
    not (xhciCapHeaderValid 0x40 ((8 <<< 24) ||| 64) -2147483648 0x1000) &&
    not (xhciCapHeaderValid 0x40 ((8 <<< 24) ||| 64) 0x2000 -2147483648))

check "w26 sim: ahciRecover skips PxSERR write on disconnect" (
    let simSerr (serr: int) =
        not (isOnes32 serr)
    not (simSerr -1) && simSerr 0 && simSerr 0x04050002)

check "w26 sim: ahciPowerStart rejects all-ones CAP and PI" (
    let simPowerStart (cap: int) (pi: int) (port: int) =
        if isOnes32 cap then -1
        elif ((cap >>> 31) &&& 1) = 0 then -2
        elif isOnes32 pi then -3
        elif port < 0 || port >= 32 || (pi &&& (1 <<< port)) = 0 then -4
        else 0
    simPowerStart -1 1 0 = -1 &&
    simPowerStart 0x00000000 1 0 = -2 &&
    simPowerStart 0x80000000 -1 0 = -3 &&
    simPowerStart 0x80000000 0x01 1 = -4 &&
    simPowerStart 0x80000000 0x01 0 = 0)

check "w26 sim: nvmeAdmin short-circuits without doorbell on CFS or disconnect" (
    let simAdmin (csts: int) =
        if isOnes32 csts || (csts &&& 2) <> 0 then struct (-1, true, false)
        else struct (0, false, true)
    simAdmin -1 = struct (-1, true, false) &&
    simAdmin 2 = struct (-1, true, false) &&
    simAdmin 3 = struct (-1, true, false) &&
    simAdmin 1 = struct (0, false, true))

check "w26 sim: hdaSetupCorbRirb fails closed if CORB or RIRB fails to stop" (
    let simCorbRirb (cctl: int) (rp1: int) (rp2: int) (rctl: int) (gctl: int) =
        if not (hdaRingStopped cctl) then 0
        elif not (hdaCorbRstOk rp1 true) then 0
        elif not (hdaCorbRstOk rp2 false) then 0
        elif not (hdaRingStopped rctl) then 0
        elif isOnes32 gctl then 0
        else 1
    simCorbRirb 0x02 0x8000 0 0 0 = 0 &&
    simCorbRirb 0xFF 0x8000 0 0 0 = 0 &&
    simCorbRirb 0 0x8000 0 0x02 0 = 0 &&
    simCorbRirb 0 0x8000 0 0xFF 0 = 0 &&
    simCorbRirb 0 0x8000 0 0 -1 = 0 &&
    simCorbRirb 0 0x8000 0 0 0x101 = 1)

check "w26 sim: xhciBiosHandoff aborts cleanly on 0xFF owned or all-ones ctl" (
    let simHandoff (owned: int) (ctl: int) =
        if owned = 0xFF then struct (false, false)
        else
            let wroteForce = (owned &&& 1) <> 0
            let wroteCtl = not (isOnes32 ctl)
            struct (wroteForce, wroteCtl)
    simHandoff 0xFF 0 = struct (false, false) &&
    simHandoff 0x01 -1 = struct (true, false) &&
    simHandoff 0x01 0 = struct (true, true) &&
    simHandoff 0x00 -1 = struct (false, false) &&
    simHandoff 0x00 0 = struct (false, true))

check "w26 sim: xhciControlXfer fails slot with XHCI_CC_GONE on invalid EP0 ring" (
    let simCtrlSubmit (slotFailed: bool ref) (ringValid: bool) =
        if not ringValid then
            slotFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let f1 = ref false
    let r1 = simCtrlSubmit f1 false
    let f2 = ref false
    let r2 = simCtrlSubmit f2 true
    r1 = XHCI_CC_GONE && f1.Value &&
    r2 = CC_SUCCESS && not f2.Value)

// ---- Wave 27: AHCI DMA base/S3/port-init/power-IO, NVMe MDTS/NS/CQ-DB, HDA STATESTS/stService/alloc, xHCI event-TRB/EpReady/run ----
let private ahciDmaBaseValid (addr: int64) (align: int64) : bool =
    addr > 0L && align > 0L && (align &&& (align - 1L)) = 0L &&
    not (isOnes32 (int addr)) && not (isOnes32 (int (addr >>> 32))) &&
    (addr &&& (align - 1L)) = 0L

let private hdaStatestsMask (raw: int) (resetOk: bool) : int =
    if not resetOk || raw = 0xFFFF || isOnes32 raw then 0 else raw &&& 0x7FFF

let private xhciClsEventTrbIdx (ringValid: bool) (ringBase: int64) (evtPtr: int64) (ringSize: int) : int =
    if not ringValid || ringBase <= 0L || ringSize <= 1 || evtPtr < ringBase then -1
    else
        let pos = evtPtr - ringBase
        if pos >= int64 ((ringSize - 1) * 16) || (pos &&& 15L) <> 0L then -1
        else int (pos >>> 4)

check "w27 source sync: ahciDmaBaseValid helper and S3 PxCLB/PxFB validation" (
    containsBlock "drivers/storage/ahci.fs" """let ahciDmaBaseValid (addr: int64) (align: int64) : bool =
    addr > 0L && align > 0L && (align &&& (align - 1L)) = 0L &&
    not (isOnes32 (int addr)) && not (isOnes32 (int (addr >>> 32))) &&
    (addr &&& (align - 1L)) = 0L""" &&
    containsBlock "drivers/storage/ahci.fs" "    let clbRaw = regRd64Halves regs 0<regoff>\n    let fbRaw = regRd64Halves regs 8<regoff>\n    if not (ahciDmaBaseValid clbRaw 1024L) || not (ahciDmaBaseValid fbRaw 256L) then\n        kernelPanic \"AHCI S3 invalid DMA base\"")

check "w27 source sync: ahciPortInit, ahciPowerRestore, and ahciPowerIo guards" (
    containsBlock "drivers/storage/ahci.fs" "        if not (isOnes32 (portR ps 0x30<regoff>)) then portW ps 0x30<regoff> (-1)\n        if not (isOnes32 (portR ps 0x10<regoff>)) then portW ps 0x10<regoff> (-1)" &&
    containsBlock "drivers/storage/ahci.fs" "        let ieCur = if identified && (not queued || fifo <> 0) then portR ps 0x14<regoff> else -1\n        if identified && (not queued || fifo <> 0) && not (isOnes32 ieCur) then" &&
    containsBlock "drivers/storage/ahci.fs" "            if fifo <> 0 then ringFree fifo" &&
    containsBlock "drivers/storage/ahci.fs" "    if isOnes32 (portR ps 0x14<regoff>) then kernelPanic \"AHCI S3 controller disconnected\"" &&
    containsBlock "drivers/storage/ahci.fs" "            if not (ahciPrdOk (dmaRaw addr) (int ahciSectorBytes) true) then BDEV_EINVAL")

check "w27 source sync: nvmeReap CQ doorbell guard" (
    containsBlock "drivers/storage/nvme.fs" "        if nvmeCfs c = 0 then nvmeW32 c (nvmeCqDb c 1) (ncGet c NC_IOCQH)")

check "w27 source sync: hdaStatestsMask, stService disconnect, and hdaInit dmaPagesTry" (
    containsBlock "drivers/audio/hda.fs" """let hdaStatestsMask (raw: int) (resetOk: bool) : int =
    if not resetOk || raw = 0xFFFF || isOnes32 raw then 0 else raw &&& 0x7FFF""" &&
    containsBlock "drivers/audio/hda.fs" "                d.CodecMask <- hdaStatestsMask (hdaR16 d hdaStatests) true" &&
    containsBlock "drivers/audio/hda.fs" "        if st = 0xFF then\n            let draining = s = 0 && tg d 566 = 1\n            ts d (566 + s) 0\n            stStop d s |> ignore\n            if draining then pcmAck d.Client.Ack -19" &&
    containsBlock "drivers/audio/hda.fs" "    let corb = dmaPagesTry 1<pages>\n    let posBuf = dmaPagesTry 1<pages>")

check "w27 source sync: xhciClsEventTrbIdx, usbClsCompleteEvent, usbClsEpReady, and xhciRun guards" (
    containsBlock "drivers/usb/xhci.fs" """let xhciClsEventTrbIdx (ringValid: bool) (ringBase: int64) (evtPtr: int64) (ringSize: int) : int =
    if not ringValid || ringBase <= 0L || ringSize <= 1 || evtPtr < ringBase then -1
    else
        let pos = evtPtr - ringBase
        if pos >= int64 ((ringSize - 1) * 16) || (pos &&& 15L) <> 0L then -1
        else int (pos >>> 4)""" &&
    containsBlock "drivers/usb/xhci.fs" "                let trbIdx = xhciClsEventTrbIdx (dmaBufValid ring) (if dmaBufValid ring then dmaRaw (dmaBufDma ring) else 0L) evtPtr USB_CLS_RING_SIZE" &&
    containsBlock "drivers/usb/xhci.fs" "        if not (dmaBufValid ring) then ()\n        elif op = 14L || op = 17L then" &&
    containsBlock "drivers/usb/xhci.fs" "        elif not (dmaBufValid (usbCeRing hc slot dci)) then\n            xhciFailSlot hc slot\n            XHCI_CC_GONE" &&
    containsBlock "drivers/usb/xhci.fs" "    if isOnes32 (regRd32 op 0<regoff>) then false")

check "w27 pure: ahciDmaBaseValid checks alignment, zero, and full/torn all-ones" (
    ahciDmaBaseValid 0x100000L 1024L &&
    ahciDmaBaseValid 0x100100L 256L &&
    ahciDmaBaseValid 0x200000400L 1024L &&
    not (ahciDmaBaseValid 0L 1024L) &&
    not (ahciDmaBaseValid -1L 1024L) &&
    not (ahciDmaBaseValid 0xFFFFFFFFL 256L) &&
    not (ahciDmaBaseValid 0x00000002FFFFFFFFL 1024L) &&
    not (ahciDmaBaseValid 0xFFFFFFFF00100000L 1024L) &&
    not (ahciDmaBaseValid 0x100200L 1024L) &&
    not (ahciDmaBaseValid 0x100080L 256L) &&
    not (ahciDmaBaseValid 0x100000L 0L) &&
    not (ahciDmaBaseValid 0x100000L 300L))

check "w27 pure: nvmeMaxTransferBytes avoids shift overflow and validates inputs" (
    nvmeMaxTransferBytes 0 0 131072 = 131072 &&
    nvmeMaxTransferBytes 0 1 131072 = 8192 &&
    nvmeMaxTransferBytes 0 4 131072 = 65536 &&
    nvmeMaxTransferBytes 0 5 131072 = 131072 &&
    nvmeMaxTransferBytes 0 255 131072 = 131072 &&
    nvmeMaxTransferBytes 15 4 131072 = 131072 &&
    nvmeMaxTransferBytes 15 100 131072 = 131072 &&
    nvmeMaxTransferBytes 1 0 131072 = 131072 &&
    nvmeMaxTransferBytes 1 1 131072 = 16384 &&
    nvmeMaxTransferBytes -1 1 131072 = 0 &&
    nvmeMaxTransferBytes 16 1 131072 = 0 &&
    nvmeMaxTransferBytes 0 -1 131072 = 0 &&
    nvmeMaxTransferBytes 0 1 0 = 0)

check "w27 pure: hdaStatestsMask clears on reset failure, disconnect, and bit 15" (
    hdaStatestsMask 0x0001 true = 0x0001 &&
    hdaStatestsMask 0x8005 true = 0x0005 &&
    hdaStatestsMask 0x7FFF true = 0x7FFF &&
    hdaStatestsMask 0xFFFF true = 0 &&
    hdaStatestsMask -1 true = 0 &&
    hdaStatestsMask 0x0005 false = 0)

check "w27 pure: xhciClsEventTrbIdx rejects invalid rings, zero base, wrap, misalignment, and link TRB" (
    xhciClsEventTrbIdx true 0x200000L 0x200000L 256 = 0 &&
    xhciClsEventTrbIdx true 0x200000L 0x200FE0L 256 = 254 &&
    xhciClsEventTrbIdx true 0x200000L 0x200FF0L 256 = -1 &&
    xhciClsEventTrbIdx true 0x200000L 0x200008L 256 = -1 &&
    xhciClsEventTrbIdx true 0x200000L 0x1FFFF0L 256 = -1 &&
    xhciClsEventTrbIdx true 0x200000L -1L 256 = -1 &&
    xhciClsEventTrbIdx true 0L 0x10L 256 = -1 &&
    xhciClsEventTrbIdx false 0x200000L 0x200000L 256 = -1 &&
    xhciClsEventTrbIdx true 0x200000L 0x200000L 1 = -1 &&
    xhciClsEventTrbIdx true 0x7FFFFFFFFFFFFF00L 0x7FFFFFFFFFFFFF10L 256 = 1)

check "w27 sim: ahciPortInit frees fifo and returns null if PxIE reads all-ones" (
    let simPortFinish (identified: bool) (queued: bool) (fifo: int) (ieCur: int) =
        let ok = identified && (not queued || fifo <> 0) && not (isOnes32 ieCur)
        if ok then struct (true, false)
        else struct (false, fifo <> 0)
    simPortFinish true true 7 -1 = struct (false, true) &&
    simPortFinish true true 7 0 = struct (true, false) &&
    simPortFinish true true 0 0 = struct (false, false) &&
    simPortFinish true false 0 -1 = struct (false, false) &&
    simPortFinish false true 0 0 = struct (false, false))

check "w27 sim: nvmeIdCtrl and nvmeReap fail closed on torn MPSMIN or CFS" (
    let simIdCtrl (cap: int64) (mdts: int) =
        if nvmeCapDisconnected cap then -1
        else
            let shift = int ((cap >>> 48) &&& 0xFL)
            let maxB = nvmeMaxTransferBytes shift mdts 131072
            if shift <> 0 || maxB <= 0 then -2 else maxB
    let simCqDb (n: int) (csts: int) = n > 0 && not (isOnes32 csts) && (csts &&& 2) = 0
    simIdCtrl 0x00000000000103FFL 4 = 65536 &&
    simIdCtrl 0x00010000000103FFL 4 = -2 &&
    simIdCtrl 0x00000000FFFFFFFFL 4 = -1 &&
    simCqDb 1 1 &&
    not (simCqDb 0 1) &&
    not (simCqDb 1 2) &&
    not (simCqDb 1 -1))

check "w27 sim: hda stService stops stream and acks drain on 0xFF sdSts" (
    let simStSvc (sdSts: int) (draining: bool) =
        if sdSts = 0xFF then struct (true, false, if draining then -19 else 0)
        else struct (false, true, 0)
    simStSvc 0xFF true = struct (true, false, -19) &&
    simStSvc 0xFF false = struct (true, false, 0) &&
    simStSvc 0x04 false = struct (false, true, 0))

check "w27 sim: usbClsEpReady fails slot with XHCI_CC_GONE on invalid ring" (
    let simEpReady (epCtxOk: bool) (ringValid: bool) (slotFailed: bool ref) =
        if not epCtxOk then 19
        elif not ringValid then
            slotFailed.Value <- true
            XHCI_CC_GONE
        else CC_SUCCESS
    let f1 = ref false
    let r1 = simEpReady true false f1
    let f2 = ref false
    let r2 = simEpReady true true f2
    let f3 = ref false
    let r3 = simEpReady false false f3
    r1 = XHCI_CC_GONE && f1.Value &&
    r2 = CC_SUCCESS && not f2.Value &&
    r3 = 19 && not f3.Value)

// ---- Wave 28: AHCI LBA48/BAR5/disconnect, NVMe CQE/NN/MiB/DB, HDA ELD/stSetup/barMap, xHCI doorbell/isoch/init ----
let private ahciLba48Valid (lba: int64) (cnt: int) : bool =
    lba >= 0L && lba <= 0xFFFFFFFFFFFFL && cnt >= 0 && cnt <= 0xFFFF


let private nvmeCqeAssocOk (sqid: int) (expectedSqid: int) (sqhd: int) (qDepth: int) (cidValid: bool) : bool =
    qDepth > 0 && sqid = expectedSqid && sqhd >= 0 && sqhd < qDepth && cidValid

let private nvmeCapMiB (nsze: int64) (bs: int) : int64 =
    if nsze <= 0L || bs <= 0 then 0L
    elif bs <= 1048576 && (1048576 % bs) = 0 then nsze / int64 (1048576 / bs)
    else (nsze >>> 20) * int64 bs

let private hdaEldValid (len: int) (size: int) (maxLen: int) : bool =
    size >= 8 && len >= 20 && len <= maxLen && len <= size - 8

let private xhciDoorbellValid (slot: int) (dci: int) (maxSlots: int) : bool =
    if maxSlots <= 0 || maxSlots > 255 then false
    elif slot = 0 then dci = 0
    else slot > 0 && slot <= maxSlots && dci >= 1 && dci <= 31

let private xhciIsoPacketMeta (len: int) (maxPacket: int) (burst: int) (super: bool) : struct (int * int) =
    if len < 0 || maxPacket <= 0 || burst < 0 || burst > 15 then struct (-1, -1)
    elif not super then struct (0, 0)
    else
        let packets = if len = 0 then 1 else int ((int64 len + int64 maxPacket - 1L) / int64 maxPacket)
        let perBurst = burst + 1
        struct ((packets - 1) / perBurst, (packets - 1) % perBurst)

check "w28 source sync: ahciLba48Valid, PxIE/IS disconnect guards, sigv disconnect, and BAR5 barIsMem" (
    containsBlock "drivers/storage/ahci.fs" """let ahciLba48Valid (lba: int64) (cnt: int) : bool =
    lba >= 0L && lba <= 0xFFFFFFFFFFFFL && cnt >= 0 && cnt <= 0xFFFF""" &&
    containsBlock "drivers/storage/ahci.fs" "    if not (ahciLba48Valid lba cnt) then kernelPanic \"AHCI: invalid LBA48 command geometry\"" &&
    containsBlock "drivers/storage/ahci.fs" "                    elif isOnes32 sigv then\n                        ahciPortLog ps \"controller disconnected during port init\\n\"" &&
    containsBlock "drivers/storage/ahci.fs" "                    if not (isOnes32 (hbaR h 0x08<regoff>)) then hbaW h 0x08<regoff> (-1)" &&
    containsBlock "drivers/storage/ahci.fs" "                    if not (isOnes32 (portR ps 0x14<regoff>)) then portW ps 0x14<regoff> 0" &&
    containsBlock "drivers/storage/ahci.fs" "    if isOnes32 (portR ps 0x14<regoff>) then kernelPanic \"AHCI S3 controller disconnected\"\n    portW ps 0x14<regoff> 0" &&
    containsBlock "drivers/storage/ahci.fs" "    if isOnes32 ghc || isOnes32 (hbaR h 0x08<regoff>) then kernelPanic \"AHCI S3 controller disconnected\"" &&
    containsBlock "drivers/storage/ahci.fs" "    let bar = pciBarOf b 5\n    let abar = if barIsMem bar then barMap bar else mmioOf 0L")

check "w28 source sync: nvmeCqeAssocOk, nvmeCapMiB and doorbell CFS guards" (
    containsBlock "drivers/storage/nvme.fs" """let nvmeCqeAssocOk (sqid: int) (expectedSqid: int) (sqhd: int) (qDepth: int) (cidValid: bool) : bool =
    qDepth > 0 && sqid = expectedSqid && sqhd >= 0 && sqhd < qDepth && cidValid""" &&
    containsBlock "drivers/storage/nvme.fs" """let nvmeCapMiB (nsze: int64) (bs: int) : int64 =
    if nsze <= 0L || bs <= 0 then 0L
    elif bs <= 1048576 && (1048576 % bs) = 0 then nsze / int64 (1048576 / bs)
    else (nsze >>> 20) * int64 bs""" &&
    containsBlock "drivers/storage/nvme.fs" "if not (nvmeCqeAssocOk (kRd16 cqe 10<bytes>) 0 (kRd16 cqe 8<bytes>) nvmeAqDepth ((dw3 &&& 0xFFFF) = expected)) then st <- -1" &&
    containsBlock "drivers/storage/nvme.fs" "if nvmeCfs c = 0 then nvmeW32 c (nvmeCqDb c 0) nh" &&
    containsBlock "drivers/storage/nvme.fs" "        if nvmeCfs c = 0 then nvmeW32 c (nvmeSqDb c 1) nt" &&
    containsBlock "drivers/storage/nvme.fs" "if not (nvmeCqeAssocOk (kRd16 cqe 10<bytes>) 1 (kRd16 cqe 8<bytes>) qd (m <> 0)) then")

check "w28 source sync: hdaEldValid, stSetup dmaPagesTry, hdaInit cleanup, and hdaBoot barMap check" (
    containsBlock "drivers/audio/hda.fs" """let hdaEldValid (len: int) (size: int) (maxLen: int) : bool =
    size >= 8 && len >= 20 && len <= maxLen && len <= size - 8""" &&
    containsBlock "drivers/audio/hda.fs" "    if hdaDisplayPortValid port && hdaEldValid len (int size) adEldMax then" &&
    containsBlock "drivers/audio/hda.fs" "    let bdl = dmaPagesTry 1<pages>\n    let ring = dmaPagesTry (audPeriods * 1<pages>)" &&
    containsBlock "drivers/audio/hda.fs" "    if not (stSetup d 0) || not (stSetup d 1) then" &&
    containsBlock "drivers/audio/hda.fs" "        pageFreeContiguousK d.Mem 2<pages>" &&
    containsBlock "drivers/audio/hda.fs" "                let mapped = barMap bar\n                if mapped = mmioOf 0L then None")

check "w28 source sync: xhciDoorbellValid, xhciIsoPacketMeta, usbClsIso guards, and xhciInit dmaPagesTry" (
    containsBlock "drivers/usb/xhci.fs" """let xhciDoorbellValid (slot: int) (dci: int) (maxSlots: int) : bool =
    if maxSlots <= 0 || maxSlots > 255 then false
    elif slot = 0 then dci = 0
    else slot > 0 && slot <= maxSlots && dci >= 1 && dci <= 31""" &&
    containsBlock "drivers/usb/xhci.fs" "    if xhciDoorbellValid slot dci hc.xhciMaxSlots then" &&
    containsBlock "drivers/usb/xhci.fs" """let xhciIsoPacketMeta (len: int) (maxPacket: int) (burst: int) (super: bool) : struct (int * int) =
    if len < 0 || maxPacket <= 0 || burst < 0 || burst > 15 then struct (-1, -1)
    elif not super then struct (0, 0)
    else
        let packets = if len = 0 then 1 else int ((int64 len + int64 maxPacket - 1L) / int64 maxPacket)
        let perBurst = burst + 1
        struct ((packets - 1) / perBurst, (packets - 1) % perBurst)""" &&
    containsBlock "drivers/usb/xhci.fs" "esit <= 0 || maxPacket <= 0 || burst < 0 || burst > 15 then" &&
    containsBlock "drivers/usb/xhci.fs" "    let dcbaap = dmaPagesTry 1<pages>\n    let cmdRing = dmaPagesTry 1<pages>\n    let evtRing = dmaPagesTry 1<pages>\n    let evtErst = dmaPagesTry 1<pages>" &&
    containsBlock "drivers/usb/xhci.fs" "        let spArr = dmaPagesTry (((scratchCount + 511) / 512) * 1<pages>)")

check "w28 pure: ahciLba48Valid enforces 48-bit LBA and 16-bit sector count" (
    ahciLba48Valid 0L 0 &&
    ahciLba48Valid 0xFFFFFFFFFFFFL 65535 &&
    not (ahciLba48Valid -1L 1) &&
    not (ahciLba48Valid 0x1000000000000L 1) &&
    not (ahciLba48Valid 0L -1) &&
    not (ahciLba48Valid 0L 65536))

check "w28 pure: nvmeCqeAssocOk validates SQID, SQHD bounds, queue depth, and CID" (
    nvmeCqeAssocOk 0 0 0 32 true &&
    nvmeCqeAssocOk 1 1 63 64 true &&
    not (nvmeCqeAssocOk 0 1 0 32 true) &&
    not (nvmeCqeAssocOk 1 1 64 64 true) &&
    not (nvmeCqeAssocOk 1 1 -1 64 true) &&
    not (nvmeCqeAssocOk 1 1 0 0 true) &&
    not (nvmeCqeAssocOk 1 1 0 64 false))

check "w28 pure: nvmeNsScanLimit handles high-bit uint32 NN without negative signed clamp" (
    nvmeNsScanLimit 0 64 = 0 &&
    nvmeNsScanLimit 4 64 = 4 &&
    nvmeNsScanLimit 64 64 = 64 &&
    nvmeNsScanLimit 100 64 = 64 &&
    nvmeNsScanLimit 0x80000000 64 = 64 &&
    nvmeNsScanLimit -1 64 = 64 &&
    nvmeNsScanLimit 10 0 = 0)

check "w28 pure: nvmeCapMiB avoids int64 overflow on huge namespaces" (
    nvmeCapMiB 0L 512 = 0L &&
    nvmeCapMiB 2048L 512 = 1L &&
    nvmeCapMiB 256L 4096 = 1L &&
    nvmeCapMiB 0x0100000000000000L 4096 = 0x0100000000000000L / 256L &&
    nvmeCapMiB 0x7FFFFFFFFFFFFFFFL 512 = 0x7FFFFFFFFFFFFFFFL / 2048L &&
    nvmeCapMiB -10L 512 = 0L &&
    nvmeCapMiB 1024L 0 = 0L)

check "w28 pure: hdaEldValid guards size - 8 underflow and max length" (
    hdaEldValid 20 28 128 &&
    hdaEldValid 128 136 128 &&
    not (hdaEldValid 20 7 128) &&
    not (hdaEldValid 20 27 128) &&
    not (hdaEldValid 19 64 128) &&
    not (hdaEldValid 129 256 128))

check "w28 pure: xhciDoorbellValid enforces slot and DCI ranges" (
    xhciDoorbellValid 0 0 64 &&
    not (xhciDoorbellValid 0 1 64) &&
    xhciDoorbellValid 1 1 64 &&
    xhciDoorbellValid 64 31 64 &&
    not (xhciDoorbellValid 65 1 64) &&
    not (xhciDoorbellValid -1 1 64) &&
    not (xhciDoorbellValid 1 0 64) &&
    not (xhciDoorbellValid 1 32 64) &&
    not (xhciDoorbellValid 0 0 0) &&
    not (xhciDoorbellValid 1 1 256))

check "w28 pure: xhciIsoPacketMeta handles zero, invalid maxPacket/burst, and overflow-safe rounding" (
    xhciIsoPacketMeta 0 1024 0 true = struct (0, 0) &&
    xhciIsoPacketMeta 1024 1024 0 true = struct (0, 0) &&
    xhciIsoPacketMeta 1025 1024 0 true = struct (1, 0) &&
    xhciIsoPacketMeta 3072 1024 1 true = struct (1, 0) &&
    xhciIsoPacketMeta 4096 1024 1 true = struct (1, 1) &&
    xhciIsoPacketMeta 4096 1024 0 false = struct (0, 0) &&
    xhciIsoPacketMeta 1024 0 0 true = struct (-1, -1) &&
    xhciIsoPacketMeta 1024 -1 0 true = struct (-1, -1) &&
    xhciIsoPacketMeta 1024 1024 -1 true = struct (-1, -1) &&
    xhciIsoPacketMeta 1024 1024 16 true = struct (-1, -1) &&
    xhciIsoPacketMeta -1 1024 0 true = struct (-1, -1) &&
    xhciIsoPacketMeta 0x7FFFFFFF 0x40000000 15 true = struct (0, 1))

check "w28 sim: nvmeScanNs skips broadcast NSID and nvmeAdminWait/nvmeSubmit skip doorbell on CFS" (
    let simScan (nsids: int list) =
        let mutable acc = []
        let mutable stop = false
        for nsid in nsids do
            if not stop then
                if nsid = 0 then stop <- true
                elif nsid <> -1 then acc <- nsid :: acc
        List.rev acc
    let simDb (csts: int) = not (isOnes32 csts) && (csts &&& 2) = 0
    simScan [ 1; -1; 2; 0; 3 ] = [ 1; 2 ] &&
    simDb 1 &&
    not (simDb 2) &&
    not (simDb -1))

// ---- Wave 29: AHCI DMA window/port stop/S3 grant, NVMe DSTRD/queue base/NSID/CFS, HDA ring cap/display port/stop, xHCI ctrl/DCI/OOM cleanup ----
let private ahciDmaWindowOk (addr: int64) (bytes: int) (s64: bool) : bool =
    addr > 0L && bytes > 0 && (s64 || (addr <= 0x100000000L && int64 bytes <= 0x100000000L - addr))

let private ahciPortCanStop (cmdInit: int) (cmdNow: int) : bool =
    not (isOnes32 cmdInit) && not (isOnes32 cmdNow)

let private ahciGrantValid (port: int) (pi: int) (grantedSectors: int) (diskSectors: int64) : bool =
    port >= 0 && port < 32 && ((pi >>> port) &&& 1) <> 0 &&
    grantedSectors > 0 && diskSectors >= int64 grantedSectors

let private nvmeQueueBaseValid (addr: int64) : bool =
    addr > 0L && (addr &&& 0xFFFL) = 0L && not (nvmeCapDisconnected addr)

let private nvmeNsidValid (nsid: int) : bool =
    nsid <> 0 && not (isOnes32 nsid)

let private hdaRingSizeCapOk (raw: int) : bool =
    raw <> 0xFF && not (isOnes32 raw) && (((raw >>> 4) &&& 0x7) = 0 || (raw &&& 0x40) <> 0)

let private hdaDisplayPortValid (port: int) : bool =
    port >= 0 && port < 9

let private xhciCtrlLenValid (wLength: int) (hasBuf: bool) : bool =
    wLength >= 0 && wLength <= 65535 && (wLength = 0 || hasBuf)

let private xhciBuiltinDcisValid (inDci: int) (outDci: int) : bool =
    inDci >= 2 && inDci <= 31 && (inDci &&& 1) = 1 &&
    (outDci = 0 || (outDci >= 2 && outDci <= 31 && (outDci &&& 1) = 0 && outDci <> inDci))

check "w29 source sync: ahciDmaWindowOk, ahciPortCanStop, ahciGrantValid, and ahciBuild negative bytes" (
    containsBlock "drivers/storage/ahci.fs" """let ahciDmaWindowOk (addr: int64) (bytes: int) (s64: bool) : bool =
    addr > 0L && bytes > 0 && (s64 || (addr <= 0x100000000L && int64 bytes <= 0x100000000L - addr))""" &&
    containsBlock "drivers/storage/ahci.fs" """let ahciPortCanStop (cmdInit: int) (cmdNow: int) : bool =
    not (isOnes32 cmdInit) && not (isOnes32 cmdNow)""" &&
    containsBlock "drivers/storage/ahci.fs" """let ahciGrantValid (port: int) (pi: int) (grantedSectors: int) (diskSectors: int64) : bool =
    port >= 0 && port < 32 && ((pi >>> port) &&& 1) <> 0 &&
    grantedSectors > 0 && diskSectors >= int64 grantedSectors""" &&
    containsBlock "drivers/storage/ahci.fs" "    if bytes < 0<bytes> then kernelPanic \"AHCI: negative PRD byte count\"" &&
    containsBlock "drivers/storage/ahci.fs" "    elif not (ahciDmaWindowOk (dmaRaw (dmaBufDma dma)) (int pageBytes) (ahGet (ahGetPtr ps AP_HBA) AH_S64 <> 0)) then" &&
    containsBlock "drivers/storage/ahci.fs" "    elif not (ahciDmaWindowOk (dmaRaw (dmaBufDma dma)) (int (pagesToBytes memPages)) (ahGet h AH_S64 <> 0)) then" &&
    containsBlock "drivers/storage/ahci.fs" "            if ahciPortCanStop cmdInit (portR ps 0x18<regoff>) && ahciPortStop ps = 0 then kernelPanic \"AHCI: could not stop unused port\"" &&
    containsBlock "drivers/storage/ahci.fs" "    if ps = kptrNull || not (ahciGrantValid grant.Port pi grant.GrantedSectors (kRd64 ps (AP_NBLK * 1<bytes>))) then")

check "w29 source sync: nvmeQueueBaseValid, nvmeNsidValid, dup guard, disable/IR CFS guards" (
    containsBlock "drivers/storage/nvme.fs" """let nvmeQueueBaseValid (addr: int64) : bool =
    addr > 0L && (addr &&& 0xFFFL) = 0L && not (nvmeCapDisconnected addr)""" &&
    containsBlock "drivers/storage/nvme.fs" """let nvmeNsidValid (nsid: int) : bool =
    nsid <> 0 && not (isOnes32 nsid)""" &&
    containsBlock "drivers/storage/nvme.fs" "if isOnes32 (nvmeR32 c 0x1C) || isOnes32 (nvmeR32 c 0x14) then" &&
    containsBlock "drivers/storage/nvme.fs" "    elif not (nvmeQueueBaseValid (dmaRaw (ncDma c NC_ASQ_DMA))) ||\n         not (nvmeQueueBaseValid (dmaRaw (ncDma c NC_ACQ_DMA))) then" &&
    containsBlock "drivers/storage/nvme.fs" "    if not (nvmeQueueBaseValid (dmaRaw (ncDma c NC_IOCQ_DMA))) ||\n       not (nvmeQueueBaseValid (dmaRaw (ncDma c NC_IOSQ_DMA))) then" &&
    containsBlock "drivers/storage/nvme.fs" "    if not (nvmeNsidValid nsid) || nvmeNsExists c nsid then ()" &&
    containsBlock "drivers/storage/nvme.fs" "    while ((status >>> 16) &&& 1) <> phase && nvmeCfs c = 0 && not (deadlinePassed dl) do" &&
    containsBlock "drivers/storage/nvme.fs" "    if nvmeCfs c = 0 then nvmeW32 c (nvmeCqDb c 1) next")

check "w29 source sync: hdaRingSizeCapOk, hdaDisplayPortValid, hdaStopEngines, and DiDp reset" (
    containsBlock "drivers/audio/hda.fs" "let private hdaRirbSize = 0x5E<regoff>" &&
    containsBlock "drivers/audio/hda.fs" """let hdaRingSizeCapOk (raw: int) : bool =
    raw <> 0xFF && not (isOnes32 raw) && (((raw >>> 4) &&& 0x7) = 0 || (raw &&& 0x40) <> 0)""" &&
    containsBlock "drivers/audio/hda.fs" """let hdaDisplayPortValid (port: int) : bool =
    port >= 0 && port < 9""" &&
    containsBlock "drivers/audio/hda.fs" "        if not (hdaRingStopped cctl) || not (hdaRingSizeCapOk (regRd8 d.Bar hdaCorbSize)) then 0" &&
    containsBlock "drivers/audio/hda.fs" "                if not (hdaRingStopped rctl) || not (hdaRingSizeCapOk (regRd8 d.Bar hdaRirbSize)) then\n                    hdaStopEngines d ()\n                    0" &&
    containsBlock "drivers/audio/hda.fs" "    if hdaDisplayPortValid port && hdaEldValid len (int size) adEldMax then" &&
    containsBlock "drivers/audio/hda.fs" "                let port = m >>> 8\n                if hdaDisplayPortValid port then diSend d adGetEld port 0" &&
    containsBlock "drivers/audio/hda.fs" "        d.DiSads <- 0\n        d.DiDp <- 0" &&
    containsBlock "drivers/audio/hda.fs" "                if not (isOnes32 (hdaR32 d hdaIntctl)) then hdaW32 d hdaIntctl 0\n                hdaStopEngines d ()")

check "w29 source sync: xhciCtrlLenValid, xhciBuiltinDcisValid, xhciAllocTrRing dmaPagesTry, and ring/scratchpad cleanup" (
    containsBlock "drivers/usb/xhci.fs" """let xhciCtrlLenValid (wLength: int) (hasBuf: bool) : bool =
    wLength >= 0 && wLength <= 65535 && (wLength = 0 || hasBuf)""" &&
    containsBlock "drivers/usb/xhci.fs" """let xhciBuiltinDcisValid (inDci: int) (outDci: int) : bool =
    inDci >= 2 && inDci <= 31 && (inDci &&& 1) = 1 &&
    (outDci = 0 || (outDci >= 2 && outDci <= 31 && (outDci &&& 1) = 0 && outDci <> inDci))""" &&
    containsBlock "drivers/usb/xhci.fs" "    let ring = dmaPagesTry 1<pages>\n    if dmaBufValid ring then" &&
    containsBlock "drivers/usb/xhci.fs" "    elif not (xhciCtrlLenValid wLength (not (kIsNull dataBuf))) then\n        17" &&
    containsBlock "drivers/usb/xhci.fs" "        let outCtx = dmaPagesTry 1<pages>\n        let inCtxBuf = dmaPagesTry 1<pages>" &&
    containsBlock "drivers/usb/xhci.fs" "    if not (xhciBuiltinDcisValid inDci outDci) then 0" &&
    containsBlock "drivers/usb/xhci.fs" "    elif outDci <> 0 && not (xhciBuiltinEp hc slot ctx cfg cfgLen outDesc kind) then\n        xhciFreeTrRing hc slot inDci\n        0" &&
    containsBlock "drivers/usb/xhci.fs" "        let spPages = Array.create scratchCount (paddrOf 0L)" &&
    containsBlock "drivers/usb/xhci.fs" "    if dmaBufValid ring then\n        let address = dmaOfKva hid.Buffer" &&
    containsBlock "drivers/usb/xhci.fs" "    if dmaBufValid ring && dmaBufValid buf then" &&
    containsBlock "drivers/usb/xhci.fs" "            let struct (nextIdx, nextPhase) = xhciNextEvt index phase EVT_RING_SIZE")

check "w29 pure: ahciDmaWindowOk checks zero, negative, positive length, and 32-bit overflow" (
    ahciDmaWindowOk 0x1000L 4096 false &&
    ahciDmaWindowOk 0xFFFFF000L 4096 false &&
    not (ahciDmaWindowOk 0xFFFFF000L 4097 false) &&
    not (ahciDmaWindowOk 0x100000000L 1 false) &&
    ahciDmaWindowOk 0x100000000L 4096 true &&
    not (ahciDmaWindowOk 0L 4096 true) &&
    not (ahciDmaWindowOk -4096L 4096 true) &&
    not (ahciDmaWindowOk 0x1000L 0 false) &&
    not (ahciDmaWindowOk 0x1000L -1 false))

check "w29 pure: ahciPortCanStop skips stop if disconnected before or during port init" (
    ahciPortCanStop 0x10 0x10 &&
    not (ahciPortCanStop -1 0x10) &&
    not (ahciPortCanStop 0x10 -1) &&
    not (ahciPortCanStop -1 -1))

check "w29 pure: ahciGrantValid rejects unimplemented ports and zero/negative/oversized grants" (
    ahciGrantValid 0 1 1 1024L &&
    ahciGrantValid 31 (1 <<< 31) 1024 1024L &&
    not (ahciGrantValid -1 1 1 1024L) &&
    not (ahciGrantValid 32 -1 1 1024L) &&
    not (ahciGrantValid 1 1 1 1024L) &&
    not (ahciGrantValid 0 1 0 1024L) &&
    not (ahciGrantValid 0 1 -5 1024L) &&
    not (ahciGrantValid 0 1 1025 1024L))

check "w29 pure: nvmeDoorbellStrideValid bounds DSTRD to 0..8" (
    nvmeDoorbellStrideValid 0 &&
    nvmeDoorbellStrideValid 4 &&
    nvmeDoorbellStrideValid 8 &&
    not (nvmeDoorbellStrideValid -1) &&
    not (nvmeDoorbellStrideValid 9) &&
    not (nvmeDoorbellStrideValid 15))

check "w29 pure: nvmeQueueBaseValid requires non-zero 4 KiB alignment and no torn all-ones" (
    nvmeQueueBaseValid 0x1000L &&
    nvmeQueueBaseValid 0x200001000L &&
    not (nvmeQueueBaseValid 0L) &&
    not (nvmeQueueBaseValid -4096L) &&
    not (nvmeQueueBaseValid 0x1004L) &&
    not (nvmeQueueBaseValid 0x1800L) &&
    not (nvmeQueueBaseValid 0xFFFFFFFF00001000L) &&
    not (nvmeQueueBaseValid 0x00000001FFFFFFFFL))

check "w29 pure: nvmeNsidValid rejects 0 and broadcast 0xFFFFFFFF" (
    nvmeNsidValid 1 &&
    nvmeNsidValid 0x7FFFFFFF &&
    nvmeNsidValid 0x80000000 &&
    not (nvmeNsidValid 0) &&
    not (nvmeNsidValid -1))

check "w29 pure: hdaRingSizeCapOk rejects disconnect and caps without 256-entry support" (
    hdaRingSizeCapOk 0x42 &&
    hdaRingSizeCapOk 0x72 &&
    hdaRingSizeCapOk 0x00 &&
    not (hdaRingSizeCapOk 0xFF) &&
    not (hdaRingSizeCapOk -1) &&
    not (hdaRingSizeCapOk 0x22) &&
    not (hdaRingSizeCapOk 0x10) &&
    not (hdaRingSizeCapOk 0x31))

check "w29 pure: hdaDisplayPortValid matches diPinOfPort range 0..8" (
    hdaDisplayPortValid 0 &&
    hdaDisplayPortValid 8 &&
    not (hdaDisplayPortValid -1) &&
    not (hdaDisplayPortValid 9) &&
    not (hdaDisplayPortValid 99))

check "w29 pure: xhciCtrlLenValid checks 16-bit wLength and non-null buffer" (
    xhciCtrlLenValid 0 false &&
    xhciCtrlLenValid 0 true &&
    xhciCtrlLenValid 8 true &&
    xhciCtrlLenValid 65535 true &&
    not (xhciCtrlLenValid 8 false) &&
    not (xhciCtrlLenValid -1 true) &&
    not (xhciCtrlLenValid 65536 true))

check "w29 pure: xhciBuiltinDcisValid enforces odd IN and optional distinct even OUT DCIs" (
    xhciBuiltinDcisValid 3 0 &&
    xhciBuiltinDcisValid 31 0 &&
    xhciBuiltinDcisValid 3 2 &&
    xhciBuiltinDcisValid 5 4 &&
    not (xhciBuiltinDcisValid 0 0) &&
    not (xhciBuiltinDcisValid 1 0) &&
    not (xhciBuiltinDcisValid 2 0) &&
    not (xhciBuiltinDcisValid 33 0) &&
    not (xhciBuiltinDcisValid 3 1) &&
    not (xhciBuiltinDcisValid 3 3) &&
    not (xhciBuiltinDcisValid 3 5) &&
    not (xhciBuiltinDcisValid 3 32))

check "w29 sim: nvmeAddNs skips invalid and duplicate NSIDs" (
    let mutable added = []
    let simAdd nsid =
        if nvmeNsidValid nsid && not (List.contains nsid added) then
            added <- nsid :: added
    for n in [ 0; 1; -1; 1; 2; 2; 3 ] do simAdd n
    List.rev added = [ 1; 2; 3 ])

// ---- Wave 30: AHCI FRE-stop/start/cmd-header/disconnect, NVMe QD/IO-count/IDBUF/PRP/bounce, HDA RIRBSIZE/DMA-window, xHCI route/MSC/ring/notice/queue ----
let private ahciPortCanClearFre (crWaitOk: int) (cmd2: int) : bool =
    crWaitOk = 1 && not (isOnes32 cmd2)

let private ahciPortCanStart (cmd: int) (tfd: int) (ssts: int) : bool =
    not (isOnes32 cmd) && not (isOnes32 tfd) && not (isOnes32 ssts) &&
    (ssts &&& 0xF) = 3 && (tfd &&& 0x88) = 0

let private ahciCmdHeaderOk (cmd: int) (write: int) (bytes: int) : bool =
    cmd >= 0 && cmd <= 0xFF && (write = 0 || write = 1) &&
    bytes >= 0 && (bytes = 0 || ((bytes &&& 1) = 0 && bytes <= 0x400000))

let private nvmeQueueDepthValid (qd: int) : bool =
    qd >= 2 && qd <= 64

let private nvmeIoCountValid (count: int64) (maxB: int) (bs: int) : bool =
    bs > 0 && maxB >= bs && count >= 1L && count <= 65536L && count <= int64 (maxB / bs)

let private hdaDmaWindowOk (addr: int64) (bytes: int) (gcap: int) : bool =
    addr > 0L && bytes > 0 && (addr &&& 127L) = 0L &&
    ((gcap &&& 1) <> 0 || (addr <= 0x100000000L && int64 bytes <= 0x100000000L - addr))

let private xhciRouteString (parentRoute: int) (parentDepth: int) (port: int) : int =
    if parentDepth < 0 || parentDepth >= 5 || port <= 0 then -1
    else parentRoute ||| ((min port 15) <<< (parentDepth * 4))

let private xhciMscTransferValid (len: int) (hasBuf: bool) (maxLen: int) : bool =
    maxLen > 0 && len >= 0 && len <= maxLen && (len = 0 || hasBuf)

check "w30 source sync: ahciPortCanClearFre, ahciPortCanStart, ahciCmdHeaderOk, and port-stop disconnect guards" (
    containsBlock "drivers/storage/ahci.fs" """let ahciPortCanClearFre (crWaitOk: int) (cmd2: int) : bool =
    crWaitOk = 1 && not (isOnes32 cmd2)""" &&
    containsBlock "drivers/storage/ahci.fs" """let ahciPortCanStart (cmd: int) (tfd: int) (ssts: int) : bool =
    not (isOnes32 cmd) && not (isOnes32 tfd) && not (isOnes32 ssts) &&
    (ssts &&& 0xF) = 3 && (tfd &&& 0x88) = 0""" &&
    containsBlock "drivers/storage/ahci.fs" """let ahciCmdHeaderOk (cmd: int) (write: int) (bytes: int) : bool =
    cmd >= 0 && cmd <= 0xFF && (write = 0 || write = 1) &&
    bytes >= 0 && (bytes = 0 || ((bytes &&& 1) = 0 && bytes <= 0x400000))""" &&
    containsBlock "drivers/storage/ahci.fs" "        if not (ahciPortCanClearFre a cmd2) then 0" &&
    containsBlock "drivers/storage/ahci.fs" "    if not (ahciCmdHeaderOk cmd write (int bytes)) then kernelPanic \"AHCI: invalid command header\"" &&
    containsBlock "drivers/storage/ahci.fs" "                    ahciPortCanStart (portR ps 0x18<regoff>) (portR ps 0x20<regoff>) (portR ps 0x28<regoff>) &&" &&
    containsBlock "drivers/storage/ahci.fs" "        let cmdEntry = portR ps 0x18<regoff>\n        if isOnes32 cmdEntry then" &&
    containsBlock "drivers/storage/ahci.fs" "                    let cmdFail = portR ps 0x18<regoff>\n                    if ahciPortCanStop cmdFail cmdFail && ahciPortStop ps = 0 then kernelPanic \"AHCI: could not stop unregistered port\"")

check "w30 source sync: nvmeQueueDepthValid, nvmeIoCountValid, IDBUF/PRP DMA checks, and bounce handle clear" (
    containsBlock "drivers/storage/nvme.fs" """let nvmeQueueDepthValid (qd: int) : bool =
    qd >= 2 && qd <= 64""" &&
    containsBlock "drivers/storage/nvme.fs" """let nvmeIoCountValid (count: int64) (maxB: int) (bs: int) : bool =
    bs > 0 && maxB >= bs && count >= 1L && count <= 65536L && count <= int64 (maxB / bs)""" &&
    containsBlock "drivers/storage/nvme.fs" "    elif not (nvmeQueueBaseValid (dmaRaw (ncDma c NC_IDBUF_DMA))) then" &&
    containsBlock "drivers/storage/nvme.fs" "    elif not (nvmeQueueDepthValid qd) || not (nvmeQueueBaseValid (dmaRaw (ncDma c NC_PRP_DMA))) then" &&
    containsBlock "drivers/storage/nvme.fs" "        kWr32 e 16<bytes> 0\n        kWr32 e 20<bytes> 0" &&
    containsBlock "drivers/storage/nvme.fs" "        if bs <= 0L || bs > 2147483647L || not (nvmeIoCountValid cnt (ncGet c NC_MAXB) (int bs)) then ok <- 0" &&
    containsBlock "drivers/storage/nvme.fs" "    elif rop <> BDEV_FLUSH && not (nvmeIoCountValid count (ncGet c NC_MAXB) bs) then bdevComplete m BDEV_EINVAL")

check "w30 source sync: hdaDmaWindowOk and RIRBSIZE programming" (
    containsBlock "drivers/audio/hda.fs" """let hdaDmaWindowOk (addr: int64) (bytes: int) (gcap: int) : bool =
    addr > 0L && bytes > 0 && (addr &&& 127L) = 0L &&
    ((gcap &&& 1) <> 0 || (addr <= 0x100000000L && int64 bytes <= 0x100000000L - addr))""" &&
    containsBlock "drivers/audio/hda.fs" "                    regWrDmaHalves d.Bar hdaRirbLo r\n                    hdaW8 d hdaRirbSize 2\n                    hdaW16 d hdaRirbWp 0x8000" &&
    containsBlock "drivers/audio/hda.fs" "       not (hdaDmaWindowOk (dmaRaw (dmaBufDma bdl)) 4096 gcap) ||\n       not (hdaDmaWindowOk (dmaRaw (dmaBufDma ring)) stRingBytes gcap) then" &&
    containsBlock "drivers/audio/hda.fs" "       not (hdaDmaWindowOk (dmaRaw (dmaBufDma corb)) 4096 gcap) ||\n       not (hdaDmaWindowOk (dmaRaw (dmaBufDma posBuf)) 4096 gcap) then")

check "w30 source sync: xhciRouteString, xhciMscTransferValid, xhciFreeTrRing reuse, and class/notice/MSC guards" (
    containsBlock "drivers/usb/xhci.fs" """let xhciRouteString (parentRoute: int) (parentDepth: int) (port: int) : int =
    if parentDepth < 0 || parentDepth >= 5 || port <= 0 then -1
    else parentRoute ||| ((min port 15) <<< (parentDepth * 4))""" &&
    containsBlock "drivers/usb/xhci.fs" """let xhciMscTransferValid (len: int) (hasBuf: bool) (maxLen: int) : bool =
    maxLen > 0 && len >= 0 && len <= maxLen && (len = 0 || hasBuf)""" &&
    containsBlock "drivers/usb/xhci.fs" "    for dci = 1 to 31 do\n        xhciFreeTrRing hc slot dci" &&
    containsBlock "drivers/usb/xhci.fs" "            let route = xhciRouteString hub.route hub.depth port" &&
    containsBlock "drivers/usb/xhci.fs" "    if not (kIsNull e) && kRd32 e 8<bytes> > 0 then" &&
    containsBlock "drivers/usb/xhci.fs" "let usbClsCfgAlloc (len: int) =\n    if len <= 0 || len > 65535 then kptrNull" &&
    containsBlock "drivers/usb/xhci.fs" "let usbClsCfgFree (cfg: KPtr) (len: int) =\n    if not (kIsNull cfg) && len > 0 then" &&
    containsBlock "drivers/usb/xhci.fs" "            if kIsNull ptr then\n                bufRelease buf\n                false" &&
    containsBlock "drivers/usb/xhci.fs" "    if not (xhciMscTransferValid (int len) (not (kIsNull dataBuf)) (int usbMscMaxTransfer)) then" &&
    containsBlock "drivers/usb/xhci.fs" "    if f.[1] > 0 && f.[1] = usbMscMedia hc && f.[2] >= 0 && f.[3] >= 0 && f.[3] <= 1 && f.[7] = 0 then" &&
    containsBlock "drivers/usb/xhci.fs" "            elif (op = 2 || op = 3) && length > 0 && length <= int usbMscMaxTransfer && lba < hc.blocks && hc.blockSize > 0<bytes/blk> then")

check "w30 pure: ahciPortCanClearFre requires CR wait success and readable PxCMD" (
    ahciPortCanClearFre 1 0x10 &&
    ahciPortCanClearFre 1 0 &&
    not (ahciPortCanClearFre 0 0x10) &&
    not (ahciPortCanClearFre 1 -1) &&
    not (ahciPortCanClearFre 0 -1))

check "w30 pure: ahciPortCanStart checks disconnect, SSTS.DET=3, and TFD BSY/DRQ clear" (
    ahciPortCanStart 0x10 0x50 0x133 &&
    not (ahciPortCanStart -1 0x50 0x133) &&
    not (ahciPortCanStart 0x10 -1 0x133) &&
    not (ahciPortCanStart 0x10 0x50 -1) &&
    not (ahciPortCanStart 0x10 0x50 0x130) &&
    not (ahciPortCanStart 0x10 0x50 0x131) &&
    not (ahciPortCanStart 0x10 0x80 0x133) &&
    not (ahciPortCanStart 0x10 0x08 0x133))

check "w30 pure: ahciCmdHeaderOk enforces 8-bit opcode, write flag, and even PRD bounds" (
    ahciCmdHeaderOk 0x25 0 512 &&
    ahciCmdHeaderOk 0x35 1 0x400000 &&
    ahciCmdHeaderOk 0xEA 0 0 &&
    not (ahciCmdHeaderOk -1 0 512) &&
    not (ahciCmdHeaderOk 0x100 0 512) &&
    not (ahciCmdHeaderOk 0x25 2 512) &&
    not (ahciCmdHeaderOk 0x25 -1 512) &&
    not (ahciCmdHeaderOk 0x25 0 -1) &&
    not (ahciCmdHeaderOk 0x25 0 511) &&
    not (ahciCmdHeaderOk 0x25 0 0x400002))

check "w30 pure: nvmeQueueDepthValid bounds QD to 2..64" (
    nvmeQueueDepthValid 2 &&
    nvmeQueueDepthValid 32 &&
    nvmeQueueDepthValid 64 &&
    not (nvmeQueueDepthValid 0) &&
    not (nvmeQueueDepthValid 1) &&
    not (nvmeQueueDepthValid 65) &&
    not (nvmeQueueDepthValid -1))

check "w30 pure: nvmeIoCountValid checks block size, maxB, and 16-bit NLB limit" (
    nvmeIoCountValid 1L 131072 512 &&
    nvmeIoCountValid 256L 131072 512 &&
    nvmeIoCountValid 32L 131072 4096 &&
    not (nvmeIoCountValid 257L 131072 512) &&
    not (nvmeIoCountValid 0L 131072 512) &&
    not (nvmeIoCountValid -1L 131072 512) &&
    not (nvmeIoCountValid 1L 256 512) &&
    not (nvmeIoCountValid 1L 131072 0) &&
    not (nvmeIoCountValid 65537L 0x7FFFFFFF 512))

check "w30 pure: hdaDmaWindowOk checks non-zero, 128B alignment, and GCAP 64OK window" (
    hdaDmaWindowOk 0x1000L 4096 0 &&
    hdaDmaWindowOk 0xFFFFF000L 4096 0 &&
    not (hdaDmaWindowOk 0xFFFFF000L 4097 0) &&
    not (hdaDmaWindowOk 0x100000000L 4096 0) &&
    hdaDmaWindowOk 0x100000000L 4096 1 &&
    not (hdaDmaWindowOk 0L 4096 1) &&
    not (hdaDmaWindowOk -4096L 4096 1) &&
    not (hdaDmaWindowOk 0x1040L 4096 1) &&
    not (hdaDmaWindowOk 0x1000L 0 1))

check "w30 pure: xhciRouteString encodes 5 hub tiers and rejects depth overflow or invalid port" (
    xhciRouteString 0 0 1 = 0x1 &&
    xhciRouteString 0x1 1 2 = 0x21 &&
    xhciRouteString 0x4321 4 15 = 0xF4321 &&
    xhciRouteString 0 0 20 = 0xF &&
    xhciRouteString 0x12345 5 1 = -1 &&
    xhciRouteString 0 -1 1 = -1 &&
    xhciRouteString 0 0 0 = -1 &&
    xhciRouteString 0 0 -2 = -1)

check "w30 pure: xhciMscTransferValid checks non-negative bounds and buffer presence" (
    xhciMscTransferValid 0 false 2097152 &&
    xhciMscTransferValid 0 true 2097152 &&
    xhciMscTransferValid 512 true 2097152 &&
    xhciMscTransferValid 2097152 true 2097152 &&
    not (xhciMscTransferValid 512 false 2097152) &&
    not (xhciMscTransferValid -1 true 2097152) &&
    not (xhciMscTransferValid 2097153 true 2097152) &&
    not (xhciMscTransferValid 0 false 0))

printfn "PlatformPureTests: %d passed, %d failed" passed failed
if failed > 0 then exit 1
