/// Provider side of the delivery protocol. The caller binds exactly one
/// surface and its owner's output. An actor reply can never select a lane.
module DeliveryClient

open DeliveryWire

[<Struct>]
type Target =
    { Output: SendEndpoint
      Scratch: KPtr
      Desktop: CompositImage.Instance
      Slot: int
      // Below zero unless the window's client is a trusted input adapter.
      InputSource: int
      SourceLease: int64 }

let reset desktop sid = CompositImage.invoke desktop (request Reset sid false 0) |> ignore
let control desktop sid resizing op arg = CompositImage.invoke desktop (request op sid resizing arg)

let private allowed target op =
    CompositImage.invoke target.Desktop (request op target.Slot false (endpointSendRoom target.Output)) = 1L

// Record publication copies scratch synchronously. It never aliases a live
// request, and every field, including padding, is written before publication.
let private send target size =
    let tx = target.Output
    endpointTrySendRecordTo tx (endpointReceiverForSend tx) target.Scratch (size * 1<bytes>) = 1

/// Begin an input session. The caller has checked that the client is an adapter.
let session target token =
    InputSession.write target.Scratch token target.InputSource target.SourceLease
    send target InputSession.recordSize

// Session + focus-in are a single ordered control transition. Reserve both
// records before publishing either, so no key can race a stale layout.
let focusWords = 2 + (InputSession.recordSize + COMP_EV_FOCUS_SIZE) / 4

let private focus target token focused =
    let mutable e = kStruct<CompEvFocus> (compMsgInit target.Scratch COMP_EV_FOCUS_HDR)
    e.Sid <- token
    e.In <- if focused then 1 else 0
    e.Tsc <- int64 (cycles ())
    send target COMP_EV_FOCUS_SIZE

let private configure target token width height serial states =
    let mutable e = kStruct<CompEvConfigure> (compMsgInit target.Scratch COMP_EV_CONFIGURE_HDR)
    e.Sid <- token
    e.W <- width
    e.H <- height
    e.Serial <- serial
    e.States <- states
    e.Pad <- 0
    e.Tsc <- int64 (cycles ())
    send target COMP_EV_CONFIGURE_SIZE

let private close target token =
    let mutable e = kStruct<CompEvClose> (compMsgInit target.Scratch COMP_EV_CLOSE_HDR)
    e.Sid <- token
    e.Pad <- 0
    e.Tsc <- int64 (cycles ())
    send target COMP_EV_CLOSE_SIZE

// A batch needs just one receipt, even on a partial write. Only a failed
// configure can leave room for a smaller record later in the same plan.
let deliver target reply width height states =
    let mutable actions = plan reply
    let mutable sent = 0
    if actions <> 0 then
        let token = LeaseClient.token target.Desktop target.Slot
        while actions <> 0 do
            let action = actions &&& 15
            actions <- actions >>> 4
            let copied =
                match action with
                | FocusIn when target.InputSource >= 0 ->
                    endpointSendRoom target.Output >= focusWords && session target token && focus target token true
                | FocusOut | FocusIn -> focus target token (action = FocusIn)
                | Configure -> configure target token width height (serial reply) states
                | Close -> close target token
                | _ -> false
            if copied then sent <- sent ||| action
            elif action <> Configure then actions <- 0
    if sent = 0 then status reply
    else status (control target.Desktop target.Slot false Ack sent)

let key target code value stamp mods =
    if not (allowed target Key) then false
    else
        let mutable e = kStruct<CompEvKey> (compMsgInit target.Scratch COMP_EV_KEY_HDR)
        e.Sid <- LeaseClient.token target.Desktop target.Slot
        e.Code <- code
        e.Tsc <- stamp
        e.Value <- value
        e.Mods <- mods
        send target COMP_EV_KEY_SIZE

let pointer target x y buttons stamp priority =
    if allowed target (if priority then GrabMotion else Motion) then
        let mutable e = kStruct<CompEvPointer> (compMsgInit target.Scratch COMP_EV_POINTER_HDR)
        e.Sid <- LeaseClient.token target.Desktop target.Slot
        e.X <- x <<< 8
        e.Y <- y <<< 8
        e.Tsc <- stamp
        e.Buttons <- buttons
        send target COMP_EV_POINTER_SIZE |> ignore

let button target button value stamp =
    if not (allowed target Button) then false
    else
        let mutable e = kStruct<CompEvButton> (compMsgInit target.Scratch COMP_EV_BUTTON_HDR)
        e.Sid <- LeaseClient.token target.Desktop target.Slot
        e.Code <- 0x110 + button
        e.Tsc <- stamp
        e.Value <- value
        e.Pad <- 0
        send target COMP_EV_BUTTON_SIZE

/// One contact of a nested desktop, which knows it as `contact`. False if nothing
/// was sent. The surface must still have the lease which captured the contact.
let touch target token contact phase x y stamp =
    if token < 0 || LeaseClient.token target.Desktop target.Slot <> token ||
       not (allowed target (if phase = TouchSeat.Move then Motion else Button)) then false
    else
        let mutable e = kStruct<CompEvTouch> (compMsgInit target.Scratch COMP_EV_TOUCH_HDR)
        e.Sid <- token
        e.X <- x <<< 8
        e.Y <- y <<< 8
        e.Tsc <- stamp
        e.Contact <- TouchSeat.pack contact phase
        send target COMP_EV_TOUCH_SIZE

// Each record has a length word.
let private primaryWords = 2 + (COMP_EV_POINTER_SIZE + COMP_EV_BUTTON_SIZE) / 4

/// Press or release the primary button at a position. Room for both records is
/// checked first, so false means that the window saw neither.
let primary target token x y value stamp =
    if token < 0 || LeaseClient.token target.Desktop target.Slot <> token ||
       endpointSendRoom target.Output < primaryWords then false
    else
        pointer target x y value stamp true
        button target 0 value stamp

let axis target wheel hwheel stamp =
    if allowed target Axis then
        let mutable e = kStruct<CompEvAxis> (compMsgInit target.Scratch COMP_EV_AXIS_HDR)
        e.Sid <- LeaseClient.token target.Desktop target.Slot
        e.Wheel <- wheel
        e.HWheel <- hwheel
        e.Tsc <- stamp
        e.Pad <- 0
        send target COMP_EV_AXIS_SIZE |> ignore
