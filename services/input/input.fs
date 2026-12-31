[<AutoOpen>]
module InputBus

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
//   8 CAP  code 1 = REL_XY, value 1 while this producer lane has at least one
//          attached relative X/Y device, 0 once the last detaches. Idempotent
//          state, sent before the first movement; a closed lane has none.
//   9 TOUCH one direct touchscreen contact, complete in itself: no SYN follows.
//          code = phase <<< 8 ||| slot, phase 1 down, 2 move, 3 up, 4 cancel,
//          slot 0..9; value = x ||| y <<< 16, each 0..32767 over the screen.
//          A contact is identified by lane + dev + slot from its DOWN up to and
//          including its UP or CANCEL; the slot may be reused at once after that.
//          Dev is 8 for HID over I2C. For USB the first touchscreen of an xHCI
//          slot is 32 + slot (33..96) and additional ones take the lowest free
//          id in 97..159. USB ids are unique only within one controller's lane,
//          so two lanes may use the same dev for different screens.
//          Contacts changed by one report share one timestamp. CANCEL means the
//          contact was lost, not lifted; a closed lane cancels all of its own.
// Device ids are informational and are assigned by composition, not authority.
// inputRead fills one event and returns 1, -1 on timeout or -2 on disconnect.
// ============================================================================

let INPUT_KEY = 1
let INPUT_REL = 2
let INPUT_BTN = 3
let INPUT_ABS = 4
let INPUT_SYN = 5
let INPUT_MSC = 6
let INPUT_SW = 7
let INPUT_CAP = 8
let INPUT_TOUCH = 9
let SW_LID = 0
let INPUT_CAP_REL_XY = 1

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

let TOUCH_DOWN = Touchscreen.down
let TOUCH_MOVE = Touchscreen.move
let TOUCH_UP = Touchscreen.up
let TOUCH_CANCEL = Touchscreen.cancel
let TOUCH_MAX_CONTACTS = Touchscreen.maxContacts

// Phase and slot of an event's code, position from its value.
let inputTouchPhase (code: int) = Touchscreen.phase code
let inputTouchSlot (code: int) = Touchscreen.slot code
let inputTouchX (value: int) = Touchscreen.x value
let inputTouchY (value: int) = Touchscreen.y value

// USB HID keyboard-page usage -> Linux evdev KEY_*; zero means unmapped.
[<Immutable>]
let private inputEvdevKeys = [|
    0; 0; 0; 0; 30; 48; 46; 32; 18; 33; 34; 35; 23; 36; 37; 38
    50; 49; 24; 25; 16; 19; 31; 20; 22; 47; 17; 45; 21; 44; 2; 3
    4; 5; 6; 7; 8; 9; 10; 11; 28; 1; 14; 15; 57; 12; 13; 26
    27; 43; 43; 39; 40; 41; 51; 52; 53; 58; 59; 60; 61; 62; 63; 64
    65; 66; 67; 68; 87; 88; 99; 70; 119; 110; 102; 104; 111; 107; 109; 106
    105; 108; 103; 69; 98; 55; 74; 78; 96; 79; 80; 81; 75; 76; 77; 71
    72; 73; 82; 83; 86; 127; 116; 117; 183; 184; 185; 186; 187; 188; 189; 190
    191; 192; 193; 194; 0; 0; 0; 0; 0; 0; 0; 0; 0; 113; 115; 114
|]
[<Immutable>]
let private inputEvdevMods = [| 29; 42; 56; 125; 97; 54; 100; 126 |]

let inputEvdevKey (usage: int) =
    if usage >= 0 && usage < inputEvdevKeys.Length then inputEvdevKeys.[usage]
    elif usage >= 0xE0 && usage <= 0xE7 then inputEvdevMods.[usage - 0xE0]
    elif usage = 0x0C30 then 116
    elif usage = 0x0C6F then 225
    elif usage = 0x0C70 then 224
    elif usage = 0x0CB5 then 163
    elif usage = 0x0CB6 then 165
    elif usage = 0x0CB7 then 166
    elif usage = 0x0CCD then 164
    elif usage = 0x0CE2 then 113
    elif usage = 0x0CE9 then 115
    elif usage = 0x0CEA then 114
    else 0

// One producer and one consumer per channel; four words per event.
let inputNoSend = 0L<sendendpoint>
let inputNoRecv = 0L<recvendpoint>

let inputOpen () =
    let struct (ctl, tx, rx) = endpointCreate 1024
    if ctl = 0L<endpointctl> then kernelPanic "input endpoint allocation"
    struct (tx, rx)

let inputMoveSend tx owner =
    if tx = inputNoSend then tx
    else
        let moved = endpointMoveSend tx owner false
        if moved = inputNoSend then kernelPanic "input sender wiring"
        moved

let inputMoveRecv rx owner =
    let moved = endpointMoveRecv rx owner false
    if moved = inputNoRecv then kernelPanic "input receiver wiring"
    moved

let internal inputHeader kind dev code =
    (kind <<< 24) ||| ((dev &&& 0xFF) <<< 16) ||| (code &&& 0xFFFF)

// A controller that owns outstanding hardware reports must distinguish
// a full channel (0, retry later) from a retired receiver (negative).
let internal inputTrySendAt tx header value (stamp: int64<tsc>) =
    endpointTrySend4 tx header value (sx32 (int64 stamp)) (sx32 (int64 stamp >>> 32))

let inputSendAt tx header value stamp =
    if tx <> inputNoSend then inputTrySendAt tx header value stamp |> ignore

let inputSend tx kind dev code value =
    if tx <> inputNoSend then inputTrySendAt tx (inputHeader kind dev code) value (cycles ()) |> ignore

let inputSendKey tx dev usage pressed =
    inputSend tx INPUT_KEY dev usage pressed
    inputSend tx INPUT_SYN dev 0 0

// Relative-axes attachment of one lane. A full queue leaves the latest state
// pending; the producer retries the flush, and never blocks on its consumer.
type InputRelative =
    { RelativeOutput: SendEndpoint
      RelativeDevice: int
      mutable RelativeAttached: bool
      mutable RelativePublished: bool }

let inputRelative tx dev =
    { RelativeOutput = tx; RelativeDevice = dev; RelativeAttached = false; RelativePublished = false }

// False only while a change still waits for queue room. A closed or absent
// receiver has nothing left to learn.
let inputRelativeFlush (r: InputRelative) =
    if r.RelativeAttached = r.RelativePublished then true
    elif r.RelativeOutput <> inputNoSend &&
         inputTrySendAt r.RelativeOutput (inputHeader INPUT_CAP r.RelativeDevice INPUT_CAP_REL_XY)
             (if r.RelativeAttached then 1 else 0) (cycles ()) = 0 then false
    else
        r.RelativePublished <- r.RelativeAttached
        true

let inputRelativeSet (r: InputRelative) attached =
    r.RelativeAttached <- attached
    inputRelativeFlush r

[<Struct>]
type InputOutputs ={ Monitor: SendEndpoint; Desktop: SendEndpoint }

let inputMoveOutputs (ports: InputOutputs) owner =
    { Monitor = inputMoveSend ports.Monitor owner; Desktop = inputMoveSend ports.Desktop owner }

// The desktop receives the native desktop protocol, including direct touch, but
// not touchpad multitouch slots or lid-switch notifications. The owning driver
// chooses whether to wire it.
let inputPublish (ports: InputOutputs) kind dev code value =
    let header = inputHeader kind dev code
    let stamp = cycles ()
    let monitor =
        if ports.Monitor <> inputNoSend && inputTrySendAt ports.Monitor header value stamp = 0 then 1 else 0
    let desktop =
        if ports.Desktop <> inputNoSend &&
           (kind = INPUT_KEY || kind = INPUT_REL || kind = INPUT_BTN || kind = INPUT_SYN || kind = INPUT_CAP ||
            kind = INPUT_TOUCH) &&
           inputTrySendAt ports.Desktop header value stamp = 0 then 1 else 0
    monitor + desktop

// The diagnostic monitor is a dedicated consumer. Wait for a full burst
// there, never for the desktop, which has its own frame admission policy.
let inputBackoff (ports: InputOutputs) =
    let room = endpointSendRoom ports.Monitor
    if room >= 0 && room < 128 then
        syncUntil (EndpointWritable (ports.Monitor, 128)) deadlineNever |> ignore

let inputStamp lo hi =
    ((u32ToI64 hi <<< 32) ||| u32ToI64 lo) * 1L<tsc>

type InputEvent =
    { mutable Header: int
      mutable Value: int
      mutable Timestamp: int64<tsc> }

let inputRead rx (ev: InputEvent) (deadline: Deadline) =
    let header = syncUntil (endpointRecvEvent rx) deadline
    if header < 0 then header
    else
        let struct (status, value, lo, hi) = endpointTryRead3 rx
        if status = 1 then
            ev.Header <- header
            ev.Value <- value
            ev.Timestamp <- inputStamp lo hi
        status

// Generic Input.protocol.fs event adapter: PS/2, USB HID, touchpad, ACPI
// buttons, virtio-input, and BT HOGP all emit typed Input.Event values here.
let inputButtonCode (b: Input.ButtonId) =
    match b with
    | Input.ButtonId.Left -> 0
    | Input.ButtonId.Right -> 1
    | Input.ButtonId.Middle -> 2
    | Input.ButtonId.Side -> 3
    | Input.ButtonId.Extra -> 4

let inputButtonOfIndex (i: int) =
    if i = 0 then Input.ButtonId.Left
    elif i = 1 then Input.ButtonId.Right
    elif i = 2 then Input.ButtonId.Middle
    elif i = 3 then Input.ButtonId.Side
    else Input.ButtonId.Extra

let inputSendEvent (tx: SendEndpoint) (dev: int) (ev: Input.Event) =
    if tx <> inputNoSend then
        match ev with
        | Input.Event.Key (code, action) ->
            let v = match action with Input.KeyAction.Down -> 1 | Input.KeyAction.Up -> 0 | Input.KeyAction.Repeat -> 2
            inputSend tx INPUT_KEY dev code v
        | Input.Event.PointerRel (dx, dy) ->
            if dx <> 0 then inputSend tx INPUT_REL dev 0 dx
            if dy <> 0 then inputSend tx INPUT_REL dev 1 dy
        | Input.Event.PointerAbs (x, y, _, _) ->
            inputSend tx INPUT_ABS dev ABS_X x
            inputSend tx INPUT_ABS dev ABS_Y y
        | Input.Event.Scroll (axis, delta) ->
            if delta <> 0 then
                let code = match axis with Input.ScrollAxis.Horizontal -> 6 | Input.ScrollAxis.Vertical -> 8
                inputSend tx INPUT_REL dev code delta
        | Input.Event.Button (btn, action) ->
            let v = match action with Input.ButtonAction.Pressed -> 1 | Input.ButtonAction.Released -> 0
            inputSend tx INPUT_BTN dev (inputButtonCode btn) v
        | Input.Event.Switch (kind, active) ->
            let code =
                match kind with
                | Input.SwitchKind.Lid -> SW_LID
                | Input.SwitchKind.TabletMode -> 1
                | Input.SwitchKind.HeadphoneJack -> 2
                | Input.SwitchKind.MicMute -> 3
            inputSend tx INPUT_SW dev code (if active then 1 else 0)
        | Input.Event.Touch (slot, trackingId, phase, tool, x, y) ->
            let down =
                match phase with
                | Input.TouchPhase.Down | Input.TouchPhase.Move -> true
                | Input.TouchPhase.Up | Input.TouchPhase.Cancel -> false
            inputSend tx INPUT_ABS dev ABS_MT_SLOT slot
            inputSend tx INPUT_ABS dev ABS_MT_TRACKING_ID (if down then trackingId else -1)
            inputSend tx INPUT_ABS dev ABS_MT_POSITION_X x
            inputSend tx INPUT_ABS dev ABS_MT_POSITION_Y y
            let toolCode =
                match tool with
                | Input.TouchTool.Palm -> MT_TOOL_PALM
                | Input.TouchTool.Finger | Input.TouchTool.Pen -> MT_TOOL_FINGER
            inputSend tx INPUT_ABS dev ABS_MT_TOOL_TYPE toolCode
        | Input.Event.Gesture (kind, fingers, dx, dy) ->
            match kind with
            | Input.GestureKind.TwoFingerScroll ->
                if dx <> 0 then inputSend tx INPUT_REL dev 6 dx
                if dy <> 0 then inputSend tx INPUT_REL dev 8 dy
            | Input.GestureKind.Tap ->
                let btn = if fingers >= 2 then 1 else 0
                inputSend tx INPUT_BTN dev btn 1
                inputSend tx INPUT_SYN dev 0 0
                inputSend tx INPUT_BTN dev btn 0
            | Input.GestureKind.Pinch | Input.GestureKind.Swipe | Input.GestureKind.Hold -> ()
        | Input.Event.LedState _ -> ()
        | Input.Event.Sync _ ->
            inputSend tx INPUT_SYN dev 0 0

let inputPublishEvent (ports: InputOutputs) (dev: int) (ev: Input.Event) =
    match ev with
    | Input.Event.Key (code, action) ->
        let v = match action with Input.KeyAction.Down -> 1 | Input.KeyAction.Up -> 0 | Input.KeyAction.Repeat -> 2
        inputPublish ports INPUT_KEY dev code v
    | Input.Event.Switch (kind, active) ->
        let code =
            match kind with
            | Input.SwitchKind.Lid -> SW_LID
            | Input.SwitchKind.TabletMode -> 1
            | Input.SwitchKind.HeadphoneJack -> 2
            | Input.SwitchKind.MicMute -> 3
        inputPublish ports INPUT_SW dev code (if active then 1 else 0)
    | Input.Event.Button (btn, action) ->
        let v = match action with Input.ButtonAction.Pressed -> 1 | Input.ButtonAction.Released -> 0
        inputPublish ports INPUT_BTN dev (inputButtonCode btn) v
    | Input.Event.PointerRel (dx, dy) ->
        (if dx <> 0 then inputPublish ports INPUT_REL dev 0 dx else 0) +
        (if dy <> 0 then inputPublish ports INPUT_REL dev 1 dy else 0)
    | Input.Event.Scroll (axis, delta) ->
        if delta <> 0 then
            let code = match axis with Input.ScrollAxis.Horizontal -> 6 | Input.ScrollAxis.Vertical -> 8
            inputPublish ports INPUT_REL dev code delta
        else 0
    | Input.Event.Sync count ->
        inputPublish ports INPUT_SYN dev 0 (int count)
    | _ ->
        inputSendEvent ports.Monitor dev ev
        0
