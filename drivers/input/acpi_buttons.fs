module Actor

open ButtonWire

// intel-hid HDEM indices -> consumer-page usage (0 = unmapped).
let private hidKey (idx: int) =
    if idx = 16 then 0x0CE2
    elif idx = 17 then 0x0CE9
    elif idx = 18 then 0x0CEA
    elif idx = 19 then 0x0C6F
    elif idx = 20 then 0x0C70
    else 0

let private onNotify paths value =
    if value = 0x80 && paths &&& lidPath <> 0 then evalLid
    elif value = 0x80 && paths &&& (powerPath ||| fixedPowerPath) <> 0 then keyDown 0x0C30
    elif value = 0x86 then keyDown 0x0C6F
    elif value = 0x87 then keyDown 0x0C70
    elif value = 0xC0 && paths &&& hidPath <> 0 then evalHdem
    else logIgnored

// Project an ACPI button action onto the hardware-agnostic Input contract.
let toInputEvent (action: int64) : Input.Event option =
    let t = tag action
    let v = arg action
    if t = switchTag && (v = 0 || v = 1) then
        Some (Input.Event.Switch (Input.SwitchKind.Lid, v = 1))
    elif t = downTag then
        Some (Input.Event.Key (v, Input.KeyAction.Down))
    elif t = upTag then
        Some (Input.Event.Key (v, Input.KeyAction.Up))
    else None

// One outstanding action per instance. The action itself is the continuation:
// a key-down retains the code for key-up, even with other instances running.
let create () : (int64 -> int64) =
    let mutable pending = start
    let mutable initial = false
    let mutable lidValue = 0
    fun input ->
        let value = arg input
        let next =
            if pending = start && input = start then subscribe
            elif pending = subscribe then
                if input = ack then findLid
                elif input = unavailable then logUnavailable
                else stop
            elif pending = findLid && (input = found || input = missing) then
                initial <- input = found
                findPower
            elif pending = findPower && (input = found || input = missing) then findHid
            elif pending = findHid && (input = found || input = missing) then logDevices
            elif pending = logDevices && input = ack then
                if initial then evalLid else receive
            elif pending = evalLid && tag input = evaluatedTag then
                lidValue <- value
                if value >= 0 then lidSwitch (if value = 0 then 1 else 0)
                elif initial then logInitial value
                else logLid
            elif tag pending = switchTag && input = ack then
                if initial then logInitial lidValue else logLid
            elif tag pending = initialTag && input = ack then
                initial <- false
                receive
            elif pending = receive && isNotify input then
                onNotify (notifyPaths input) value
            elif pending = evalHdem && tag input = evaluatedTag then
                let code = hidKey value
                if code = 0 then logUnmapped else keyDown code
            elif tag pending = downTag && input = ack then keyUp (arg pending)
            elif tag pending = upTag && input = ack then logKey
            elif (pending = logLid || pending = logKey || pending = logUnmapped || pending = logIgnored) && input = ack then receive
            else stop // disconnect, failed subscription after logging, or out-of-order response
        pending <- next
        next
