module Touchscreen

// ============================================================================
// HID absolute direct multitouch (Digitizers / Touch Screen). Transport
// independent: the owner supplies byte readers and receives one event per
// changed contact. Touchpads, pens and mice are never claimed here.
//
// Event: code = phase <<< 8 ||| slot, value = x ||| y <<< 16, both axes scaled
// to 0..32767. Slots are local to a device and stable from down to up/cancel.
//
// With a Contact Count, reports make up frames and an omitted contact has
// lifted. A screen with one finger per report and no count is serial: each
// report changes only the contact it names, and omission means nothing.
// ============================================================================

let maxContacts = 10
let down = 1
let move = 2
let up = 3
let cancel = 4

let phase (code: int) = code >>> 8
let slot (code: int) = code &&& 255
let x (value: int) = value &&& 65535
let y (value: int) = (value >>> 16) &&& 65535

// Field table: contact count and scan time, then five fields per finger.
let private countField = 0
let private scanField = 1
let private tipField = 0
let private confidenceField = 1
let private idField = 2
let private xField = 3
let private yField = 4
let private fingerBase i = 2 + i * 5
let private fieldCount = 52

/// Offsets are in bits from the start of the report, including its ID byte.
/// Size zero marks an absent optional field.
type Layout =
    { Bytes: int      // of the touch report
      InputBytes: int // of the longest input report under any ID
      ReportId: int   // 0 = unnumbered
      Fingers: int    // finger collections per report
      Offsets: int[]
      Sizes: int[]
      Minimum: int64[]
      Maximum: int64[] }

type Probe =
    | NotScreen
    | Invalid
    | Screen of Layout

// --- report descriptor ------------------------------------------------------
// Global items. The logical maximum is signed only if the minimum is
// negative, which is not known until the main item, so keep both readings.
let private gPage = 0
let private gMinimum = 1
let private gMaxSigned = 2
let private gMaxUnsigned = 3
let private gSize = 4
let private gCount = 5
let private gReport = 6
let private globalWords = 8
let private maxPushed = 8
let private maxUsages = 64

// Tags a one/two-byte usage, which takes the page current at its main item.
let private shortUsage = 0x100000000L

type private Parser =
    { Globals: int64[]          // current state, then the pushed copies
      mutable Pushed: int
      Usages: int64[]           // first, last pairs
      mutable UsageCount: int
      mutable UsageMinimum: int64
      mutable OddUsages: bool   // delimiters, overflow or an inverted range
      InputBits: int64[]        // per report ID
      Limit: int64
      mutable Depth: int
      mutable Collections: int
      mutable InScreen: bool
      mutable FingerDepth: int  // 0 = outside a finger
      mutable Numbered: bool
      mutable Found: bool
      mutable Bad: bool
      mutable TouchId: int
      mutable Count: int        // completed finger collections
      FieldOffsets: int[]
      FieldSizes: int[]
      FieldMin: int64[]
      FieldMax: int64[] }

let private parser maxBytes : Parser =
    { Globals = Array.zeroCreate (globalWords * (maxPushed + 1)); Pushed = 0
      Usages = Array.zeroCreate (2 * maxUsages); UsageCount = 0; UsageMinimum = -1L; OddUsages = false
      InputBits = Array.zeroCreate 256; Limit = int64 maxBytes * 8L
      Depth = 0; Collections = 0; InScreen = false; FingerDepth = 0
      Numbered = false; Found = false; Bad = false; TouchId = -1; Count = 0
      FieldOffsets = Array.zeroCreate fieldCount; FieldSizes = Array.zeroCreate fieldCount
      FieldMin = Array.zeroCreate fieldCount; FieldMax = Array.zeroCreate fieldCount }

let private fullUsage (p: Parser) (value: int64) =
    if value >= shortUsage then (p.Globals.[gPage] <<< 16) ||| (value - shortUsage) else value

// Element index of a usage within a main item, by range rather than by
// element so that a huge report count costs nothing. -1 = not present.
let private locate (p: Parser) (wanted: int64) =
    let mutable found = -1L
    let mutable skipped = 0L
    for i = 0 to p.UsageCount - 1 do
        let first = fullUsage p p.Usages.[2 * i]
        let last = fullUsage p p.Usages.[2 * i + 1]
        if found < 0L && wanted >= first && wanted <= last then found <- skipped + wanted - first
        skipped <- skipped + last - first + 1L
    found

let private claim (p: Parser) index (wanted: int64) (flags: int64) (start: int64) =
    let at = locate p wanted
    if at >= 0L && at < p.Globals.[gCount] then
        let size = p.Globals.[gSize]
        let offset = start + at * size
        let id = int p.Globals.[gReport]
        let axis = index >= 2 && (index - 2) % 5 >= xField
        let minimum = p.Globals.[gMinimum]
        let maximum = if minimum < 0L then p.Globals.[gMaxSigned] else p.Globals.[gMaxUnsigned]
        // Only absolute variables, in a single report, can be a contact.
        if index >= fieldCount || (flags &&& 6L) <> 2L || size < 1L || size > 32L || offset + size > p.Limit ||
           (p.TouchId >= 0 && p.TouchId <> id) || (axis && minimum >= maximum) then p.Bad <- true
        elif p.FieldSizes.[index] = 0 then
            p.TouchId <- id
            p.FieldOffsets.[index] <- int offset
            p.FieldSizes.[index] <- int size
            p.FieldMin.[index] <- minimum
            p.FieldMax.[index] <- maximum
        // Repeated coordinates are the contact's center; the tip comes first.
        elif not axis then p.Bad <- true

let private inputItem (p: Parser) (flags: int64) =
    let id = int p.Globals.[gReport]
    let start = p.InputBits.[id] + (if id = 0 then 0L else 8L)
    p.InputBits.[id] <- p.InputBits.[id] + p.Globals.[gSize] * p.Globals.[gCount]
    if p.InScreen && (flags &&& 1L) = 0L then
        if p.OddUsages then p.Bad <- true
        else
            // These describe the whole report, even when declared in a finger.
            claim p countField 0x0D0054L flags start
            claim p scanField 0x0D0056L flags start
            if p.FingerDepth <> 0 then
                let f = fingerBase p.Count
                claim p (f + tipField) 0x0D0042L flags start
                claim p (f + confidenceField) 0x0D0047L flags start
                claim p (f + idField) 0x0D0051L flags start
                claim p (f + xField) 0x010030L flags start
                claim p (f + yField) 0x010031L flags start

let private openCollection (p: Parser) (kind: int64) =
    let usage = if p.UsageCount = 0 then -1L else fullUsage p p.Usages.[0]
    p.Depth <- p.Depth + 1
    p.Collections <- p.Collections + 1
    if p.Depth = 1 then
        if kind = 1L && usage = 0x0D0004L then
            p.InScreen <- true
            p.Found <- true
    // Some firmware (ASUS 0486:0185) opens its second finger while the page is
    // still Generic Desktop, which itself reserves usage 0x22.
    elif p.InScreen && (usage = 0x0D0022L || usage = 0x010022L) then
        if p.FingerDepth <> 0 then p.Bad <- true
        p.FingerDepth <- p.Depth
    if p.InScreen && p.OddUsages then p.Bad <- true

let private closeFinger (p: Parser) =
    p.FingerDepth <- 0
    // A finger past the table either claimed nothing or is already Bad.
    if p.Count < maxContacts then
        let f = fingerBase p.Count
        let mutable present = 0
        let mutable required = 0
        for i = 0 to 4 do
            if p.FieldSizes.[f + i] <> 0 then
                present <- present + 1
                if i <> confidenceField then required <- required + 1
        // A collection may hold only features or vendor data.
        if required = 4 then p.Count <- p.Count + 1
        elif present <> 0 then p.Bad <- true

let private closeCollection (p: Parser) =
    if p.Depth = 0 then p.Bad <- true
    else
        if p.Depth = p.FingerDepth then closeFinger p
        p.Depth <- p.Depth - 1
        if p.Depth = 0 then p.InScreen <- false

let private mainItem (p: Parser) tag value =
    if p.UsageMinimum >= 0L then p.OddUsages <- true
    if tag = 8 then inputItem p value
    elif tag = 10 then openCollection p value
    elif tag = 12 then closeCollection p
    p.UsageCount <- 0
    p.UsageMinimum <- -1L
    p.OddUsages <- false

let private copyGlobals (p: Parser) source target =
    for i = 0 to globalWords - 1 do
        p.Globals.[target * globalWords + i] <- p.Globals.[source * globalWords + i]

let private globalItem (p: Parser) tag (value: int64) (signed: int64) =
    if tag = 0 then
        if value > 65535L then p.Bad <- true
        p.Globals.[gPage] <- value
    elif tag = 1 then p.Globals.[gMinimum] <- signed
    elif tag = 2 then
        p.Globals.[gMaxSigned] <- signed
        p.Globals.[gMaxUnsigned] <- value
    elif tag = 7 || tag = 9 then
        // Keeps every later bit offset far inside 64 bits.
        if value > 65535L then p.Bad <- true
        elif tag = 7 then p.Globals.[gSize] <- value
        else p.Globals.[gCount] <- value
    elif tag = 8 then
        if value < 1L || value > 255L then p.Bad <- true
        else
            p.Globals.[gReport] <- value
            p.Numbered <- true
    elif tag = 10 then
        if p.Pushed = maxPushed then p.Bad <- true
        else
            p.Pushed <- p.Pushed + 1
            copyGlobals p 0 p.Pushed
    elif tag = 11 then
        if p.Pushed = 0 then p.Bad <- true
        else
            copyGlobals p p.Pushed 0
            p.Pushed <- p.Pushed - 1
    elif tag > 11 then p.Bad <- true

let private addUsages (p: Parser) (first: int64) (last: int64) =
    // Both ends of a range must name their page the same way.
    if p.UsageCount = maxUsages || first < 0L || last < first || (first >>> 32) <> (last >>> 32) then
        p.OddUsages <- true
    else
        p.Usages.[2 * p.UsageCount] <- first
        p.Usages.[2 * p.UsageCount + 1] <- last
        p.UsageCount <- p.UsageCount + 1

let private localItem (p: Parser) tag (value: int64) size =
    let usage = if size = 4 then value else value + shortUsage
    if tag = 0 then addUsages p usage usage
    elif tag = 1 then p.UsageMinimum <- usage
    elif tag = 2 then
        addUsages p p.UsageMinimum usage
        p.UsageMinimum <- -1L
    elif tag = 10 then p.OddUsages <- true

let private wireBytes (p: Parser) id =
    if p.InputBits.[id] = 0L then 0L
    else (p.InputBits.[id] + 7L) / 8L + (if p.Numbered then 1L else 0L)

let private layout (p: Parser) maxBytes =
    // Without a count, several fingers per report could be a frame or deltas.
    let ambiguous = p.FieldSizes.[countField] = 0 && p.Count > 1
    // Once any report is numbered, unnumbered input can't be told apart.
    if p.Count = 0 || ambiguous || (p.Numbered && p.InputBits.[0] > 0L) then Invalid
    else
        let mutable longest = 0L
        for id = 0 to 255 do longest <- max longest (wireBytes p id)
        if longest > int64 maxBytes then Invalid
        else
            Screen { Bytes = int (wireBytes p p.TouchId); InputBytes = int longest
                     ReportId = p.TouchId; Fingers = p.Count
                     Offsets = p.FieldOffsets; Sizes = p.FieldSizes
                     Minimum = p.FieldMin; Maximum = p.FieldMax }

/// Invalid covers malformed descriptors and touch screens this module cannot
/// drive; neither may fall back to another pointing driver. No input report of a
/// Screen, whatever its ID, is longer than maxBytes.
let probe (read: int -> int) (length: int) (maxBytes: int) : Probe =
    let p = parser maxBytes
    let mutable at = 0
    while not p.Bad && at < length do
        let prefix = read at &&& 255
        if prefix = 0xFE then
            // Long items carry no standard data; step over them.
            if length - at < 3 then p.Bad <- true
            else at <- at + 3 + (read (at + 1) &&& 255)
            if at > length then p.Bad <- true
        else
            let size = if (prefix &&& 3) = 3 then 4 else prefix &&& 3
            if length - at <= size then p.Bad <- true
            else
                let mutable value = 0L
                for i = 0 to size - 1 do
                    value <- value ||| (int64 (read (at + 1 + i) &&& 255) <<< (8 * i))
                let sign = if size = 0 then 0L else 1L <<< (8 * size - 1)
                let signed = (value ^^^ sign) - sign
                let kind = (prefix >>> 2) &&& 3
                let tag = prefix >>> 4
                if kind = 0 then mainItem p tag value
                elif kind = 1 then globalItem p tag value signed
                elif kind = 2 then localItem p tag value size
                at <- at + 1 + size
    if p.Bad || p.Depth <> 0 || p.Collections = 0 then Invalid
    elif not p.Found then NotScreen
    else layout p maxBytes

// --- input reports ----------------------------------------------------------
// Contact state bits, as decoded into the frame buffer.
let private tipBit = 1
let private palmBit = 2

// A frame has at most maxContacts entries. A serial device with a scan time
// keeps every ID reported at the current one instead: enough for all contacts to
// be replaced at once, plus a last entry that is only ever scratch.
let private frameEntries (layout: Layout) =
    if layout.Sizes.[countField] = 0 && layout.Sizes.[scanField] <> 0 then 2 * maxContacts + 1
    else maxContacts

type Device =
    { Layout: Layout
      Read: int -> int
      Emit: int -> int -> unit
      Active: int64[]           // raw contact ID per slot, -1 = free
      Points: int[]             // last emitted position per slot
      FrameIds: int64[]
      FramePoints: int[]
      FrameStates: int[]
      mutable Expected: int     // nonzero while a hybrid frame is incomplete
      mutable Received: int
      mutable Closed: bool      // serial only: reset since the last report in order
      mutable Scan: int64       // of the last report in order, even if partial
      mutable Seen: int64 }     // when that report arrived in ms, or -1

let create (layout: Layout) (read: int -> int) (emit: int -> int -> unit) : Device =
    let entries = frameEntries layout
    { Layout = layout; Read = read; Emit = emit
      Active = Array.create maxContacts -1L; Points = Array.zeroCreate maxContacts
      FrameIds = Array.zeroCreate entries; FramePoints = Array.zeroCreate entries
      FrameStates = Array.zeroCreate entries
      Expected = 0; Received = 0; Closed = false; Scan = 0L; Seen = -1L }

let private emit (d: Device) phase slot = d.Emit ((phase <<< 8) ||| slot) d.Points.[slot]

/// Cancels every contact and drops an incomplete frame. The last scan time is
/// kept, and closed to IDs not yet seen at it as well, so that a report queued
/// before the reset cannot touch down again.
let reset (device: Device) : unit =
    device.Expected <- 0
    device.Closed <- true
    for i = 0 to maxContacts - 1 do
        if device.Active.[i] >= 0L then
            device.Active.[i] <- -1L
            emit device cancel i

let private reject (d: Device) =
    reset d
    false

// At most 32 bits at any bit offset, hence five bytes.
let private field (d: Device) index =
    let offset = d.Layout.Offsets.[index]
    let size = d.Layout.Sizes.[index]
    let first = offset >>> 3
    let mutable data = 0L
    for i = first to (offset + size - 1) >>> 3 do
        data <- data ||| (int64 (d.Read i &&& 255) <<< (8 * (i - first)))
    (data >>> (offset &&& 7)) &&& ((1L <<< size) - 1L)

let private axis (d: Device) index =
    let minimum = d.Layout.Minimum.[index]
    let maximum = d.Layout.Maximum.[index]
    let sign = if minimum < 0L then 1L <<< (d.Layout.Sizes.[index] - 1) else 0L
    let value = (field d index ^^^ sign) - sign
    let range = maximum - minimum
    int (((max minimum (min maximum value) - minimum) * 32767L + range / 2L) / range)

let private decode (d: Device) finger target =
    let f = fingerBase finger
    let tip = if field d (f + tipField) <> 0L then tipBit else 0
    let trusted = d.Layout.Sizes.[f + confidenceField] = 0 || field d (f + confidenceField) <> 0L
    d.FrameStates.[target] <- if trusted then tip else tip ||| palmBit
    d.FrameIds.[target] <- field d (f + idField)
    d.FramePoints.[target] <- axis d (f + xField) ||| (axis d (f + yField) <<< 16)

let private slotOf (d: Device) (id: int64) =
    let mutable found = -1
    for i = 0 to maxContacts - 1 do
        if found < 0 && d.Active.[i] = id then found <- i
    found

// State of a contact in the completed frame; one it omits has lifted. A
// touching entry wins over a cleared placeholder with the same ID.
let private stateOf (d: Device) (id: int64) =
    let mutable state = 0
    for i = 0 to d.Received - 1 do
        if d.FrameIds.[i] = id && (state &&& tipBit) = 0 then state <- d.FrameStates.[i]
    state

let private distinct (d: Device) =
    let mutable ok = true
    for i = 1 to d.Received - 1 do
        for j = 0 to i - 1 do
            if d.FrameIds.[i] = d.FrameIds.[j] && (d.FrameStates.[i] &&& d.FrameStates.[j] &&& tipBit) <> 0 then
                ok <- false
    ok

// Firmware may zero the coordinates of a lift; keep the last known position.
let private release (d: Device) slot state =
    d.Active.[slot] <- -1L
    // Confidence revoked on the liftoff itself is still a palm.
    emit d (if (state &&& palmBit) <> 0 then cancel else up) slot

// Lands or moves a touching entry, given the slot its ID holds or -1. Without a
// free slot a new contact is ignored.
let private touch (d: Device) entry held =
    let point = d.FramePoints.[entry]
    let target = if held >= 0 then held else slotOf d -1L
    if target >= 0 && (held < 0 || d.Points.[target] <> point) then
        d.Active.[target] <- d.FrameIds.[entry]
        d.Points.[target] <- point
        emit d (if held < 0 then down else move) target

// Releases go first, so a frame of ten new contacts always finds free slots.
let private publish (d: Device) =
    d.Expected <- 0
    for i = 0 to maxContacts - 1 do
        if d.Active.[i] >= 0L then
            let state = stateOf d d.Active.[i]
            if state <> tipBit then release d i state
    for i = 0 to d.Received - 1 do
        if d.FrameStates.[i] = tipBit then touch d i (slotOf d d.FrameIds.[i])

// One serial report. Reports sharing a scan time may name different contacts,
// but a repeated one can only release: it must neither touch down again after
// its lift nor leave a contact stuck.
let private change (d: Device) fresh =
    if fresh then d.Received <- 0
    let entry = d.Received
    decode d 0 entry
    let id = d.FrameIds.[entry]
    let state = d.FrameStates.[entry]
    let held = slotOf d id
    let mutable repeated = entry = d.FrameIds.Length - 1
    for i = 0 to entry - 1 do
        if d.FrameIds.[i] = id then repeated <- true
    if repeated && (state = tipBit || held < 0) then false
    else
        if not repeated then d.Received <- entry + 1
        if state = tipBit then touch d entry held
        elif held >= 0 then release d held state
        true

// Scan time normally counts 100 us ticks in 16 bits.
let private usualPeriod = 65536L

// True once half a period of ticks has passed since the last report in order.
let private idle (d: Device) (now: int64) period = (now - d.Seen) * 20L >= period

// The counter wraps after its declared maximum, unless the values themselves
// show that maximum to be wrong.
let private scanPeriod (d: Device) scan =
    let full = 1L <<< d.Layout.Sizes.[scanField]
    let declared = d.Layout.Maximum.[scanField] + 1L
    if d.Layout.Minimum.[scanField] = 0L && declared > 1L && declared < full && max scan d.Scan < declared then declared
    else full

// Serial order: up to half a period ahead is newer, anything else a replay or
// trailing padding. An idle panel may resume anywhere in the cycle, so order
// means nothing after half a period of silence. A counter wider than usual may
// restart as well, and must not lock its panel out for days.
let private newer (d: Device) scan now =
    if d.Layout.Sizes.[scanField] = 0 || d.Seen < 0L then true
    else
        let period = scanPeriod d scan
        let ahead = if scan >= d.Scan then scan - d.Scan else scan - d.Scan + period
        idle d now (min period usualPeriod) || (ahead > 0L && ahead * 2L <= period)

// The first report of a frame announces the total; continuations carry zero.
let private collect (d: Device) (count: int) =
    let mutable ok = true
    if d.Expected = 0 then
        d.Expected <- count
        d.Received <- 0
        // An empty frame has no tips. Otherwise this is a continuation
        // whose first report was lost.
        if count = 0 then
            for i = 0 to d.Layout.Fingers - 1 do
                if field d (fingerBase i + tipField) <> 0L then ok <- false
    let n = min d.Layout.Fingers (d.Expected - d.Received)
    for i = 0 to n - 1 do decode d i (d.Received + i)
    d.Received <- d.Received + n
    if not ok || not (distinct d) then reject d
    else
        if d.Received = d.Expected then publish d
        true

/// True if the report was accepted, including part of a hybrid frame. Unrelated
/// and stale reports return false without effect; a malformed touch report
/// returns false and cancels all contacts. now is a monotonic time in ms; it only
/// qualifies this report, so silence alone never ends a contact.
let report (device: Device) (length: int) (now: int64) : bool =
    let l = device.Layout
    if length < 1 then reject device
    elif l.ReportId <> 0 && (device.Read 0 &&& 255) <> l.ReportId then false
    elif length < l.Bytes then reject device
    elif l.Sizes.[countField] = 0 then
        let scan = if l.Sizes.[scanField] = 0 then 0L else field device scanField
        let fresh = newer device scan now
        if (fresh || (scan = device.Scan && not device.Closed)) && change device fresh then
            device.Closed <- false
            device.Scan <- scan
            device.Seen <- now
            true
        else false
    else
        let count = field device countField
        let scan = if l.Sizes.[scanField] = 0 then 0L else field device scanField
        // The usual period also bounds partial frames without a scan time, and
        // leaves those of a very coarse one time to complete.
        let continues =
            device.Expected > 0 && count = 0L && scan = device.Scan && not (idle device now usualPeriod)
        if count > int64 maxContacts then reject device
        elif not continues && not (newer device scan now) then false
        else
            if device.Expected > 0 && not continues then reset device
            device.Scan <- scan
            device.Seen <- now
            collect device (int count)
