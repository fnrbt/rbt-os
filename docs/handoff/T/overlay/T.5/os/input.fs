[<AutoOpen>]
module Input

// ============================================================================
// Input events (track T, format agreed with L): producers (touchpad, PS/2,
// USB HID) post events; each consumer subscribes and gets its own ring, so
// consumers block on Recv instead of polling shared queues.
//
// One event = 4 ring words, written in one go (slots first, then head += 4,
// so a reader never sees half an event):
//   w0 = kind <<< 24 ||| dev <<< 16 ||| code    w1 = value (signed 32)
//   w2 = TSC low 32                             w3 = TSC high 32
// Kinds and codes (codes are Linux evdev numbers where evdev has one):
//   1 KEY  code = HID usage (page 7; modifiers 0xE0..0xE7), value 1 down / 0 up / 2 repeat;
//          codes >= 0x100 are 0x0C00 | consumer-page usage: 0x0C30 power,
//          0x0C6F / 0x0C70 brightness up / down, 0x0CE2 mute, 0x0CE9 / 0x0CEA
//          volume up / down
//   2 REL  code REL_X 0, REL_Y 1, REL_HWHEEL 6, REL_WHEEL 8; value = delta
//   3 BTN  code 0 left, 1 right, 2 middle, 3 side, 4 extra; value 1 / 0
//   4 ABS  code ABS_X 0, ABS_Y 1, ABS_MT_SLOT 0x2f, ABS_MT_POSITION_X 0x35,
//          ABS_MT_POSITION_Y 0x36, ABS_MT_TOOL_TYPE 0x37 (0 finger, 2 palm),
//          ABS_MT_TRACKING_ID 0x39 (-1 = contact lifted)
//   5 SYN  end of one device report; value = contact count (touch), else 0
//   6 MSC  code 5 = MSC_TIMESTAMP (device scan time)
//   7 SW   code 0 = SW_LID, value 1 closed / 0 open
// dev = inputDevRegister id.
//
//   inputDevRegister kind maxX maxY resX resY maxContacts -> dev (1..15)
//   inputSubscribe kindMask -> ring (bit 1 <<< kind); subscribe before the
//       producers start and hand the ring to the consumer proc
//   inputPost kind dev code value     any proc, any CPU
//   inputRead ring ev timeoutTsc -> 1 (ev.[0] w0, ev.[1] value, ev.[2] TSC low 32,
//       ev.[3] TSC high 32 when ev has 4 entries) | 0; timeoutTsc 0 = block
//   inputReadUs ring ev timeoutUs     the same with a microsecond timeout (syncUs)
// A full ring drops the whole event and counts it (inputDropped ring).
// ============================================================================

let INPUT_KEY = 1
let INPUT_REL = 2
let INPUT_BTN = 3
let INPUT_ABS = 4
let INPUT_SYN = 5
let INPUT_MSC = 6
let INPUT_SW = 7
let SW_LID = 0

let ABS_X = 0
let ABS_Y = 1
let ABS_MT_SLOT = 0x2f
let ABS_MT_POSITION_X = 0x35
let ABS_MT_POSITION_Y = 0x36
let ABS_MT_TOOL_TYPE = 0x37
let ABS_MT_TRACKING_ID = 0x39
let MT_TOOL_FINGER = 0
let MT_TOOL_PALM = 2
let MSC_TIMESTAMP = 5

let inputKind (w0: int) = (w0 >>> 24) &&& 0xFF
let inputDev (w0: int) = (w0 >>> 16) &&& 0xFF
let inputCode (w0: int) = w0 &&& 0xFFFF

// --- shared table (RC.md 9.3): every proc and CPU posts and subscribes, so the
// registry, the subscriber table and the lock live in one raw page, not in
// module-level F# arrays (those are per heap under rbt).  The page is taken
// on first use; the first use is on the boot CPU before procs start
// (subscribe before the producers start, see above).
//   +0     lock word (8)
//   +8     device registry: 16 x 6 int32 (kind (1 touchpad, 2 touchscreen,
//          3 mouse, 4 keyboard, 5 platform buttons), maxX, maxY, resX, resY
//          (units/mm), maxContacts); entry 0 unused
//   +400   subscriber ring handles  16 x int32
//   +464   subscriber kind masks    16 x int32
//   +528   subscriber drop counts   16 x int32
let mutable inputTab : KPtr = kptrNull
let mutable inputDevCount = 0
let inputSubMax = 16
let mutable inputSubCount = 0
let inputOffDev = 8
let inputOffRing = 400
let inputOffMask = 464
let inputOffDrops = 528

let inputTabInit () =
    if int64 inputTab = 0L then
        let p = pageAllocK ()
        kZero p 4096
        inputTab <- p

let inputSubRing (i: int) = kRd32 inputTab (inputOffRing + i * 4)
let inputSubMask (i: int) = kRd32 inputTab (inputOffMask + i * 4)
let inputSubDrops (i: int) = kRd32 inputTab (inputOffDrops + i * 4)
let inputDevInfo (dev: int) (field: int) = kRd32 inputTab (inputOffDev + (dev * 6 + field) * 4)

let inputEvLock () =
    while kXchg64 inputTab 0 1L <> 0L do
        cpuPause ()
let inputEvUnlock () =
    kWr64 inputTab 0 0L
    cpuMfence ()

let inputDevRegister (kind: int) (maxX: int) (maxY: int) (resX: int) (resY: int) (maxContacts: int) =
    inputTabInit ()
    inputEvLock ()
    let id = inputDevCount + 1
    let r =
        if id < 16 then
            let b = inputOffDev + id * 24
            kWr32 inputTab b kind
            kWr32 inputTab (b + 4) maxX
            kWr32 inputTab (b + 8) maxY
            kWr32 inputTab (b + 12) resX
            kWr32 inputTab (b + 16) resY
            kWr32 inputTab (b + 20) maxContacts
            inputDevCount <- id
            id
        else 0
    inputEvUnlock ()
    r

// 256 events per consumer
let inputRingWords = 1024

let inputSubscribe (kindMask: int) =
    let rb = ringCreate inputRingWords
    if rb = 0 then 0
    else
        inputTabInit ()
        inputEvLock ()
        let i = inputSubCount
        let r =
            if i < inputSubMax then
                kWr32 inputTab (inputOffRing + i * 4) rb
                kWr32 inputTab (inputOffMask + i * 4) kindMask
                kWr32 inputTab (inputOffDrops + i * 4) 0
                inputSubCount <- i + 1
                rb
            else 0
        inputEvUnlock ()
        r

let inputDropped (rb: int) =
    let mutable d = 0
    let mutable i = 0
    while i < inputSubCount do
        if inputSubRing i = rb then d <- inputSubDrops i
        i <- i + 1
    d

let inputDroppedAll () =
    let mutable d = 0
    let mutable i = 0
    while i < inputSubCount do
        d <- d + inputSubDrops i
        i <- i + 1
    d

// ring layout (ipc.fs): +0 head, +4 tail, +8 cap, +12 waiter pid, +16 32-bit slots
// cap is a power of two >= 8, so a 4-word event never straddles the wrap
let inputRingPut (rb: int) (w0: int) (v: int) (tsc: int64) =
    let head = ptrRead32 rb
    let tail = ptrRead32 (rb + 4)
    let cap = ptrRead32 (rb + 8)
    let mask = cap - 1
    let used = (head - tail) &&& mask
    if cap - 1 - used < 4 then 0
    else
        ptrWrite32 (rb + 16 + head * 4) w0
        ptrWrite32 (rb + 16 + ((head + 1) &&& mask) * 4) v
        ptrWrite32 (rb + 16 + ((head + 2) &&& mask) * 4) (int (tsc &&& 0xFFFFFFFFL))
        ptrWrite32 (rb + 16 + ((head + 3) &&& mask) * 4) (int (tsc >>> 32))
        cpuMfence ()
        ptrWrite32 rb ((head + 4) &&& mask)
        1

// wake the ring's reader the way ringTryWriteWake does (SLEEPING -> READY
// under schedLock only)
let inputWake (rb: int) =
    let waiter = ptrRead32 (rb + 12)
    if waiter > 0 then
        ptrWrite32 (rb + 12) 0
        spinLock schedLock
        if ptrRead64 (procDesc waiter + procState) = PROC_SLEEPING then
            ptrWrite64 (procDesc waiter + procState) PROC_READY
        spinUnlock schedLock

// Producer backpressure: a burst producer (a touchpad draining a backlog of
// reports) yields while some frame consumer's ring (subscribed to SYN) has
// room for less than about two frames (32 events, or half of a small
// ring), so the consumer runs before events have to be dropped.  No yields in
// the steady state; rings that never see SYN (key/switch-only consumers) are
// not looked at.  Bounded: a stalled consumer delays the producer by at most
// 32 yields per call, after which events drop (and are counted) as before.
let inputLowRoom = 128            // ring words (32 events)

let inputTight () =
    let mutable tight = 0
    let mutable i = 0
    while i < inputSubCount do
        if (inputSubMask i &&& (1 <<< INPUT_SYN)) <> 0 then
            let rb = inputSubRing i
            let cap = ptrRead32 (rb + 8)
            let used = (ptrRead32 rb - ptrRead32 (rb + 4)) &&& (cap - 1)
            let low = if cap / 2 < inputLowRoom then cap / 2 else inputLowRoom
            if cap - 1 - used < low then tight <- 1
        i <- i + 1
    tight

let inputBackoff () =
    let mutable g = 0
    while g < 32 && inputTight () = 1 do
        yield_ ()
        g <- g + 1

let inputPost (kind: int) (dev: int) (code: int) (value: int) =
    let w0 = ((kind &&& 0xFF) <<< 24) ||| ((dev &&& 0xFF) <<< 16) ||| (code &&& 0xFFFF)
    let tsc = int64 (cpuRdtsc ())
    let bit = 1 <<< kind
    let mutable woke = 0
    // no subscriber yet = no table yet (count > 0 implies the page exists)
    let locked = if inputSubCount > 0 then 1 else 0
    if locked = 1 then inputEvLock ()
    let n = if locked = 1 then inputSubCount else 0
    let mutable i = 0
    while i < n do
        if (inputSubMask i &&& bit) <> 0 then
            if inputRingPut (inputSubRing i) w0 value tsc = 1 then woke <- woke ||| (1 <<< i)
            else kWr32 inputTab (inputOffDrops + i * 4) (inputSubDrops i + 1)
        i <- i + 1
    if locked = 1 then inputEvUnlock ()
    i <- 0
    while i < n do
        if ((woke >>> i) &&& 1) <> 0 then inputWake (inputSubRing i)
        i <- i + 1

// 32-bit ring word -> signed (fsc reads ring words zero-extended)
let inputS32 (v: int) =
    let u = int64 v &&& 0xFFFFFFFFL
    int (if u > 0x7FFFFFFFL then u - 0x100000000L else u)

// the other three words were published together with w0
let inputTake (rb: int) (ev: int[]) (w0: int) =
    let v = ringTryRead rb
    let lo = ringTryRead rb
    let hi = ringTryRead rb
    ev.[0] <- w0
    ev.[1] <- inputS32 v
    ev.[2] <- lo
    if ev.Length > 3 then ev.[3] <- hi
    1

// timeoutTsc: 0 = block (a non-zero TSC timeout is the deprecated sync form;
// use inputReadUs)
let inputRead (rb: int) (ev: int[]) (timeoutTsc: int) =
    let w0 = sync (Recv rb) timeoutTsc
    if w0 = NOT_READY then 0 else inputTake rb ev w0

let inputReadUs (rb: int) (ev: int[]) (timeoutUs: int) =
    let w0 = syncUs (Recv rb) timeoutUs
    if w0 = NOT_READY then 0 else inputTake rb ev w0
