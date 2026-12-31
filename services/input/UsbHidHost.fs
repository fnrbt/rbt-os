module UsbHidHost

// Each actor can contribute only its own slot's keys. Keep the publication
// ledger outside the driver so unplug can release keys even after a fault.
// All key/pointer edges are emitted as hardware-agnostic Input.Event values.
type Keyboard =
    private { Instance: ActorInstance; Held: int64[]; Emit: Input.Event -> unit }

let openKeyboardEvents instance emit =
    { Instance = instance; Held = Array.zeroCreate 4; Emit = emit }

let openKeyboard instance publish =
    openKeyboardEvents instance (fun ev ->
        match ev with
        | Input.Event.Key (code, Input.KeyAction.Down) -> publish code 1
        | Input.Event.Key (code, Input.KeyAction.Up) -> publish code 0
        | _ -> ())

let private edge keyboard code pressed =
    let i = code >>> 6
    let bit = 1L <<< (code &&& 63)
    let old = keyboard.Held.[i]
    if (old &&& bit = 0L) = (pressed = 1) then
        keyboard.Held.[i] <- old ^^^ bit
        let action = if pressed = 1 then Input.KeyAction.Down else Input.KeyAction.Up
        keyboard.Emit (Input.Event.Key (code, action))

let private keys keyboard word pressed =
    for i = 2 to 7 do
        let code = UsbHidWire.usage word i
        if code > 3 && (code < 0xE0 || code > 0xE7) then edge keyboard code pressed

let reportKeyboard keyboard buffer =
    let report = kRd64 buffer 0<bytes>
    match rtActorCall keyboard.Instance (UsbHidWire.keyboard report) with
    | Some word when word &&& UsbHidWire.accepted <> 0L ->
        let changed = UsbHidWire.usage word 1
        for b = 0 to 7 do
            if (changed >>> b) &&& 1 <> 0 then edge keyboard (0xE0 + b) (int (report >>> b) &&& 1)
        keys keyboard word 0
        if word &&& UsbHidWire.more <> 0L then
            match rtActorCall keyboard.Instance UsbHidWire.presses with
            | Some down -> keys keyboard down 1
            | None -> ()
    | _ -> ()

let closeKeyboard keyboard =
    for code = 4 to 255 do edge keyboard code 0
    rtActorClose keyboard.Instance

let reportMouse instance buffer length =
    // Never give the driver stale DMA data after a three-byte completion.
    let report =
        if length >= 4 then int64 (kRd32 buffer 0<bytes>)
        else int64 (kRd8 buffer 0<bytes> ||| (kRd8 buffer 1<bytes> <<< 8) ||| (kRd8 buffer 2<bytes> <<< 16))
    rtActorCall instance (UsbHidWire.mouse report)
