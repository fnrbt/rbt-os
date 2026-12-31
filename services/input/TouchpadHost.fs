module TouchpadHost

open TouchpadWire

// Only the host can read the transfer buffer or publish input. Keep the
// release ledger here, independent of the actor's gesture/button state.
type Device =
    { Outputs: InputOutputs
      Relative: InputRelative
      mutable Instance: ActorInstance option
      mutable Held: int
      mutable LeftDevice: int
      mutable UnitsX: int
      mutable Drops: int
      Slots: int[]
      Contacts: int64[] }

let create outputs =
    let monitor = outputs.Monitor <> inputNoSend
    { Outputs = outputs; Relative = inputRelative outputs.Desktop 5; Instance = None; Held = 0; LeftDevice = 5; UnitsX = 0; Drops = 0
      Slots = Array.zeroCreate (if monitor then 16 else 0)
      Contacts = Array.zeroCreate (if monitor then 10 else 0) }

let running d =
    match d.Instance with
    | Some _ -> true
    | None -> false

let close d =
    match d.Instance with
    | None -> ()
    | Some instance ->
        d.Instance <- None
        rtActorClose instance
        let tx = d.Outputs.Desktop
        for i = 0 to 1 do
            if d.Held &&& (1 <<< i) <> 0 then
                let dev = if i = 0 then d.LeftDevice else 7
                inputSendEvent tx dev (Input.Event.Button (inputButtonOfIndex i, Input.ButtonAction.Released))
                inputSendEvent tx dev (Input.Event.Sync 0L)
        d.Held <- 0
        // The touchpad owner stops after a close, so nobody would retry a
        // detach. With no room for it, retire the lane, which also detaches.
        if not (inputRelativeSet d.Relative false) then endpointCloseSend tx |> ignore

let private call d word =
    match d.Instance with
    | None -> -1L
    | Some instance ->
        match rtActorCall instance word with
        | Some result -> result
        | None ->
            close d
            -1L

let private submit d word =
    if call d word <> ack then close d

let start d fingers maxX maxY =
    if maxX > 0 && maxX <= 65535 && maxY > 0 && maxY <= 65535 && fingers >= 0 && fingers <= 10 then
        d.Instance <- rtActorOpen 7
        submit d (geometry fingers maxX maxY)

let install d index offset size limit =
    if offset < 0 || offset > 65535 || size < 1 || size > 32 || offset + size > limit then close d
    else submit d (field index offset size)

let configure d resX resY =
    let units = call d (resolution (max 0 (min 0xFFFFFF resX)) (max 0 (min 0xFFFFFF resY)))
    if units <= 0L || units > 0xFFFFFFL then close d
    else
        d.UnitsX <- int units
        inputRelativeSet d.Relative true |> ignore
    running d

let discontinuity d =
    if call d lost <> badReport then close d

let private button d dev i down =
    let mask = 1 <<< i
    if (d.Held &&& mask <> 0) <> (down = 1) then
        d.Held <- d.Held ^^^ mask
        if i = 0 && down = 1 then d.LeftDevice <- dev
        let action = if down = 1 then Input.ButtonAction.Pressed else Input.ButtonAction.Released
        inputSendEvent d.Outputs.Desktop dev (Input.Event.Button (inputButtonOfIndex i, action))

let private move tx dev scroll x y =
    if scroll then
        if x <> 0 then inputSendEvent tx dev (Input.Event.Scroll (Input.ScrollAxis.Horizontal, x))
        if y <> 0 then inputSendEvent tx dev (Input.Event.Scroll (Input.ScrollAxis.Vertical, y))
    elif x <> 0 || y <> 0 then
        inputSendEvent tx dev (Input.Event.PointerRel (x, y))

let private click tx dev i =
    let btn = inputButtonOfIndex i
    inputSendEvent tx dev (Input.Event.Button (btn, Input.ButtonAction.Pressed))
    inputSendEvent tx dev (Input.Event.Sync 0L)
    inputSendEvent tx dev (Input.Event.Button (btn, Input.ButtonAction.Released))

// Reserve a release + SYN even during long drags; never send half a tap.
let private pointer d word =
    let tx = d.Outputs.Desktop
    let x = motionX word
    let y = motionY word
    let change = edge word
    let press = tap word
    let moved = x <> 0 || y <> 0
    if tx <> inputNoSend && (moved || change >= 0 || press >= 0) then
        // No movement may overtake a pending attachment.
        let room = if inputRelativeFlush d.Relative then endpointSendRoom tx else 0
        if room >= 24 then
            if change = 1 then button d 5 0 1
            move tx 5 (scrolling word) x y
            if change = 0 then button d 5 0 0
            if press >= 0 && d.Held = 0 then click tx 5 press
            inputSendEvent tx 5 (Input.Event.Sync 0L)
        elif room >= 0 then
            if change = 0 then
                button d 5 0 0
                inputSendEvent tx 5 (Input.Event.Sync 0L)
            if moved || change = 1 || press >= 0 then d.Drops <- d.Drops + 1

let private raw d kind code value =
    let ports = { Monitor = d.Outputs.Monitor; Desktop = inputNoSend }
    d.Drops <- d.Drops + inputPublish ports kind 5 code value

let private monitorContact d native c =
    let id = tracking c
    let down = tip c
    let mutable slot = if native then id else -1
    let mutable free = -1
    let mutable i = 0
    while slot < 0 && i < d.Slots.Length do
        if d.Slots.[i] = id + 1 then slot <- i
        if free < 0 && d.Slots.[i] = 0 then free <- i
        i <- i + 1
    if slot < 0 && down = 1 then slot <- free
    if slot >= 0 then
        d.Slots.[slot] <- if down = 1 then id + 1 else 0
        raw d INPUT_ABS ABS_MT_SLOT slot
        raw d INPUT_ABS ABS_MT_TRACKING_ID (if down = 1 then id else -1)
        raw d INPUT_ABS ABS_MT_POSITION_X (posX c)
        raw d INPUT_ABS ABS_MT_POSITION_Y (if native then signed c 47 32768 else posY c)
        if not native || down = 1 then
            raw d INPUT_ABS ABS_MT_TOOL_TYPE (if confidence c = 1 then MT_TOOL_FINGER else MT_TOOL_PALM)

// Fetch and validate the entire diagnostic scan before the first MT event.
let private monitor d native count active word =
    let mutable i = 0
    while i < count && running d do
        let c = call d (contact i)
        if c < 0L || (native && tracking c >= 5) then close d
        else d.Contacts.[i] <- c
        i <- i + 1
    if running d then
        for j = 0 to count - 1 do monitorContact d native d.Contacts.[j]
        raw d INPUT_BTN 0 (bits word 12 1L)
        raw d INPUT_SYN 0 active

// Only bytes reported by the completed transfer may cross the boundary.
let private load buffer off length =
    let mutable data = 0L
    for i = 0 to length - 1 do
        data <- data ||| (int64 (kRd8 buffer ((off + i) * 1<bytes>)) <<< (8 * i))
    data

let report d native buffer length =
    let mutable offset = 0
    while offset < length && running d do
        let n = min 7 (length - offset)
        submit d (chunk n (load buffer offset n))
        offset <- offset + n
    let now = int64 (nowMs ())
    let word = call d (if native then elan now else hid now)
    let kind = word &&& 7L
    let count = bits word 4 15L
    let active = bits word 8 15L
    if kind = padFrame && word >>> 61 = 0L && word &&& 32768L = 0L && edge word <= 1 && tap word <= 1 &&
       count <= (if native then 5 else 10) && active <= count && (native || count = active) &&
       (tap word < 0 || (edge word < 0 && motionX word = 0 && motionY word = 0)) then
        if d.Outputs.Monitor <> inputNoSend then monitor d native count active word
        if running d then pointer d word
    elif word <> badReport && (native || (word &&& ~~~droppedScan) <> partial) then close d
    word

let trackPoint d buffer =
    let word = call d (stick (load buffer 0 6))
    let buttons = bits word 4 7L
    let changed = bits word 7 7L
    let edges = bits word 10 3L
    let middle = buttons &&& 4 <> 0
    let press = word &&& 4096L <> 0L
    let x = signed word 35 1024
    let y = signed word 46 1024
    if word &&& 15L <> stickFrame || word >>> 57 <> 0L || edges &&& changed <> edges ||
       (press && (middle || changed &&& 4 = 0)) then close d
    else
        let tx = d.Outputs.Desktop
        let diagnostic = d.Outputs.Monitor
        if diagnostic <> inputNoSend then
            for i = 0 to 2 do
                if changed &&& (1 <<< i) <> 0 then
                    let action =
                        if ((buttons >>> i) &&& 1) <> 0 then Input.ButtonAction.Pressed
                        else Input.ButtonAction.Released
                    inputSendEvent diagnostic 7 (Input.Event.Button (inputButtonOfIndex i, action))
            move diagnostic 7 false (signed word 13 1024) (signed word 24 1024)
            inputSendEvent diagnostic 7 (Input.Event.Sync 0L)
        if tx <> inputNoSend && (edges <> 0 || x <> 0 || y <> 0 || press) then
            let full = not (inputRelativeFlush d.Relative) || endpointSendRoom tx < 40
            if full then d.Drops <- d.Drops + 1
            for i = 0 to 1 do
                let down = (buttons >>> i) &&& 1
                if edges &&& (1 <<< i) <> 0 && (not full || down = 0) then button d 7 i down
            if not full then
                move tx 7 middle x y
                if press then click tx 7 2
            if not full || edges &&& (~~~buttons) <> 0 then inputSendEvent tx 7 (Input.Event.Sync 0L)
