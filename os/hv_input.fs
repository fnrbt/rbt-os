[<AutoOpen>]
module HvInput

// virtio-input: eventq (guest-writable input_event records) and statusq
// (guest LED output, acknowledged without touching the host keyboard).
// The compositor sends surface-local events through the virtio-gpu proc.
let private vinSyn = 0
let private vinKey = 1
let private vinRel = 2
let private vinAbs = 3
let private vinEventBytes = 8<bytes>
let private vinKeyCount = 0x113
let private vinKeyBytes = 36<bytes>
let private vinWanted = 128<bytes>
let private vinQueued = vinWanted + vinKeyBytes
let private vinRecords = vinQueued + vinKeyBytes
let private vinCapacity = 384
let private vinIncoming = vinRecords + vinCapacity * vinEventBytes
let private vinMaxRecord = 64<bytes>
let private vinBatchMax = 256

type private VinState =
    { Page: KPtr
      mutable Head: int
      mutable Count: int
      mutable Reconcile: bool
      mutable Releasing: bool
      mutable Power: bool
      mutable Focused: bool
      mutable FromEvent: bool }

let private vinRecord st index = kAdd st.Page (vinRecords + index * vinEventBytes)

let private vinQueue st typ code value =
    let p = vinRecord st ((st.Head + st.Count) % vinCapacity)
    kWr16 p 0<bytes> typ
    kWr16 p 2<bytes> code
    kWr32 p 4<bytes> value
    st.Count <- st.Count + 1

let private vinDown st bitmap code =
    kRd8 st.Page (bitmap + (code >>> 3) * 1<bytes>) &&& (1 <<< (code &&& 7)) <> 0

let private vinSet st bitmap code down =
    let off = bitmap + (code >>> 3) * 1<bytes>
    let bit = 1 <<< (code &&& 7)
    let old = kRd8 st.Page off
    kWr8 st.Page off (if down then old ||| bit else old &&& ~~~bit)

let private vinQueueKey st code value =
    vinQueue st vinKey code value
    vinQueue st vinSyn 0 0

let private vinQueuePower st =
    if st.Power && st.Count <= vinCapacity - 4 then
        vinQueueKey st 116 1
        vinQueueKey st 116 0
        st.Power <- false

let private vinKeyEvent st code value =
    if value = 2 then
        if not st.Reconcile && st.Count <= vinCapacity - 2 && vinDown st vinQueued code then
            vinQueueKey st code 2
    elif value = 0 || value = 1 then
        let down = value = 1
        vinSet st vinWanted code down
        if not st.Reconcile && vinDown st vinQueued code <> down then
            if st.Count <= vinCapacity - 2 then
                vinQueueKey st code value
                vinSet st vinQueued code down
            else st.Reconcile <- true

// Never queue half a SYN frame. Under backpressure transitions can coalesce,
// but keep the desired state separately so a full queue never loses a release.
let private vinReconcileKeys st wanted =
    let mutable code = 1
    while code < vinKeyCount && st.Count <= vinCapacity - 2 do
        let down = wanted && vinDown st vinWanted code
        if down <> vinDown st vinQueued code then
            vinQueueKey st code (if down then 1 else 0)
            vinSet st vinQueued code down
        code <- code + 1
    code = vinKeyCount

let private vinReconcile st =
    // Refocusing before a full eventq drains does not cancel focus-out
    // releases, even if the same key is pressed again in the new focus.
    if st.Releasing && vinReconcileKeys st false then st.Releasing <- false
    if not st.Releasing then st.Reconcile <- not (vinReconcileKeys st true)

let private vinFocus st focused =
    if st.Focused && not focused then
        kZero (kAdd st.Page vinWanted) vinKeyBytes
        st.Releasing <- true
        st.Reconcile <- true
    st.Focused <- focused

let private vinOnEvent st p size =
    let hdr = kRd64 p 0<bytes>
    if size = COMP_EV_FOCUS_SIZE && hdr = COMP_EV_FOCUS_HDR then
        vinFocus st (kRd32 p 12<bytes> = 1)
    elif bqReady st.Page <> 0 then
        if size = COMP_EV_CLOSE_SIZE && hdr = COMP_EV_CLOSE_HDR then
            st.Power <- true
        elif not st.Focused then ()
        elif size = COMP_EV_KEY_SIZE && hdr = COMP_EV_KEY_HDR then
            let code = kRd32 p 12<bytes>
            if code > 0 && code < 256 then vinKeyEvent st code (kRd32 p 24<bytes>)
        elif size = COMP_EV_POINTER_SIZE && hdr = COMP_EV_POINTER_HDR then
            if st.Count < vinCapacity / 2 then
                vinQueue st vinAbs 0 (max 0 (min 32767 (kRd32 p 12<bytes>)))
                vinQueue st vinAbs 1 (max 0 (min 32767 (kRd32 p 24<bytes>)))
                vinQueue st vinSyn 0 0
        elif size = COMP_EV_BUTTON_SIZE && hdr = COMP_EV_BUTTON_HDR then
            let code = kRd32 p 12<bytes>
            let value = kRd32 p 24<bytes>
            if code >= 0x110 && code <= 0x112 && (value = 0 || value = 1) then vinKeyEvent st code value
        elif size = COMP_EV_AXIS_SIZE && hdr = COMP_EV_AXIS_HDR then
            let wheel = kRd32 p 12<bytes>
            if wheel <> 0 && st.Count < vinCapacity / 2 then
                vinQueue st vinRel 8 (-wheel)
                vinQueue st vinSyn 0 0

// Copy one complete record into writable, direct descriptors, including
// chains split across guest RAM leaves. A short or malformed chain returns
// zero bytes used and leaves the event available for the next buffer.
let private vinWrite bq head src =
    let n = bqNum bq
    let mutable d = head
    let mutable seen = 0
    let mutable off = 0<bytes>
    let mutable valid = true
    while valid && off < vinEventBytes && d < n && seen < n do
        let struct (read, iova, len, flags, next) = bqDesc bq d
        if not read || flags &&& ~~~1 <> 2 || len < 0<bytes> then valid <- false
        else
            let take = min len (vinEventBytes - off)
            if bqCopy bq iova (kAdd src off) take GuestDmaDirection.GuestDmaWrite then
                off <- off + take
                d <- if flags &&& 1 <> 0 then next else n
            else valid <- false
        seen <- seen + 1
    if off = vinEventBytes then int vinEventBytes else 0

let private vinFlush st =
    let bq = st.Page
    vinQueuePower st
    if st.Reconcile then vinReconcile st
    let mutable budget = min vinBatchMax (bqNum bq)
    let mutable done_ = 0
    while st.Count > 0 && budget > 0 do
        let head = bqPop bq
        if head >= 0 then
            let w = vinWrite bq head (vinRecord st st.Head)
            let published = bqPush bq head w
            if w <> 0 && published then
                st.Head <- (st.Head + 1) % vinCapacity
                st.Count <- st.Count - 1
                vinQueuePower st
                if st.Reconcile && st.Count = vinCapacity / 2 then vinReconcile st
            done_ <- done_ + 1
        elif bqHasWork bq = 0 then budget <- 1
        budget <- budget - 1
    done_

let private vinStatus sq =
    let mutable budget = min vinBatchMax (bqNum sq)
    let mutable done_ = 0
    while budget > 0 do
        let head = bqPop sq
        if head >= 0 then
            if bqPush sq head 0 then done_ <- done_ + 1
        elif bqHasWork sq = 0 then budget <- 1
        budget <- budget - 1
    done_

let private vinClearEvents st =
    kZero (kAdd st.Page vinWanted) (2 * vinKeyBytes)
    st.Head <- 0
    st.Count <- 0
    st.Reconcile <- false
    st.Releasing <- false
    st.Power <- false

// ring: VMM control/setup, up: VMM acknowledgements, ev: GPU input messages.
let hvInputProc (ring: int) (up: int) (slot: int) (ev: RecvEndpoint) =
    let page = pageAllocK ()
    if kIsNull page then vioBackendSend up slot VIO_CODE_FAILED
    else
        kZero page pageBytes
        let st =
            { Page = page; Head = 0; Count = 0; Reconcile = false; Releasing = false
              Power = false; Focused = false; FromEvent = false }
        let statusq = kAdd page (BQ_SIZE * 1<bytes>)
        let incoming = kAdd page vinIncoming
        let control = Recv ring
        let wait = Choose(control, Wrap(endpointRecvEvent ev, fun value -> st.FromEvent <- true; value))
        let mutable wired = int64 ev <> 0L
        vioBackendSend up slot VIO_CODE_READY
        let mutable running = true
        let mutable paused = 0
        let mutable statusPending = false
        let mutable more = false
        while running do
            st.FromEvent <- false
            let events = if wired && paused = 0 then wait else control
            let x = if more && paused = 0 then trySync events else syncUntil events deadlineNever
            let msg = if st.FromEvent then 0 else hvRingUnpack x
            if st.FromEvent then
                if x >= 8 && x <= int vinMaxRecord && x &&& 3 = 0 &&
                   endpointReadRecord ev incoming (x * 1<bytes>) = 1 then
                    vinOnEvent st incoming x
                else
                    wired <- false
                    vinFocus st false
            elif msg <> 0 then
                if msgSize msg = VIO_SETUP_SIZE then
                    let q = msgReadI64 msg 0
                    if q = 0 then bqSetup page msg
                    elif q = 1 then
                        bqSetup statusq msg
                        statusPending <- true
                msgRelease msg
            elif vioIsPauseControl x then paused <- vioBackendPause up slot paused x
            elif x &&& 0xF000 = VIO_CODE_RESET then
                kZero page (2 * BQ_SIZE * 1<bytes>)
                vinClearEvents st
                statusPending <- false
                paused <- paused &&& ~~~VIO_PAUSE_VM
                vioBackendSend up slot VIO_CODE_RESET_DONE
            elif x &&& 0xF000 = VIO_CODE_DISABLE then
                let q = x &&& 0xFF
                if q = 0 then
                    kZero page (BQ_SIZE * 1<bytes>)
                    vinClearEvents st
                elif q = 1 then
                    kZero statusq (BQ_SIZE * 1<bytes>)
                    statusPending <- false
                vioBackendSend up slot (VIO_CODE_DISABLED ||| (q <<< 4))
            elif x = RING_CLOSED || x &&& 0xF000 = VIO_CODE_EXIT then running <- false
            elif x = (VIO_CODE_NOTIFY ||| 1) then statusPending <- true
            if running && paused = 0 then
                let status = if statusPending then vinStatus statusq else 0
                statusPending <- statusPending && bqHasWork statusq = 1
                let used = if vinFlush st > 0 then 1 else 0
                more <- statusPending || (st.Count > 0 && bqHasWork page = 1)
                vioBackendQueuesUsed up slot (used ||| (if status > 0 then 2 else 0))
                if more then yield_ ()
        if int64 ev <> 0L then endpointCloseRecv ev |> ignore
        pageFreeK page
        vioBackendSend up slot VIO_CODE_GONE
