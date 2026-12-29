module RbtLayerTouchpad

open RbtLayerTest

// scripts/test_rbt_layer.sh touchpad 'touchpad 1'
// Read the actual four-word events on the compositor side of the input link.
let private expect rx kind code value =
    let struct (header, v, _, _) = endpointTryRecv4 rx
    if inputKind header <> kind || inputDev header <> 5 || inputCode header <> code || v <> value then
        kernelPanic "unexpected touchpad desktop event"

let private check () =
    picDisable ()
    procInit (int (procPitTicks () / 10000L<tsc>))
    let cmd = Array.zeroCreate 16
    if hidFeatureHeader cmd 0x1222 0x3423 0x24 3 <> 7 ||
       cmd.[0] <> 0x22 || cmd.[1] <> 0x12 || cmd.[2] <> 0x3f || cmd.[3] <> 3 ||
       cmd.[4] <> 0x24 || cmd.[5] <> 0x23 || cmd.[6] <> 0x34 then
        kernelPanic "extended HID-over-I2C mode feature"
    if hidFeatureHeader cmd 0x22 0x23 15 2 <> 7 || cmd.[2] <> 0x3f || cmd.[4] <> 15 ||
       hidFeatureHeader cmd 0x22 0x23 14 2 <> 6 || cmd.[2] <> 0x3e || cmd.[4] <> 0x23 then
        kernelPanic "HID-over-I2C feature ID escape boundary"
    let struct (tx, rx) = inputOpen ()
    let ports = { Monitor = inputNoSend; Desktop = tx }
    // One contact per packet, including multi-packet PTP scans.
    let policy = TouchpadHost.create ports
    TouchpadHost.start policy 1 1216 680
    let install i off size = TouchpadHost.install policy i off size 56
    install 0 0 8
    install 2 8 1
    install 3 9 1
    install 4 10 1
    install 5 16 8
    install 6 24 16
    install 7 40 16
    if not (TouchpadHost.configure policy 12 12) then kernelPanic "touchpad actor setup"
    // Configuration attaches the relative axes once, before any report.
    expect rx INPUT_CAP INPUT_CAP_REL_XY 1
    if endpointTryRecv rx <> NOT_READY then kernelPanic "unexpected event after touchpad attach"
    let buf = pageAllocK ()
    if kIsNull buf then kernelPanic "touchpad report allocation"
    let packet n button id x y =
        kWr8 buf 0<bytes> n
        kWr8 buf 1<bytes> (button ||| 6)
        kWr8 buf 2<bytes> id
        kWr8 buf 3<bytes> (x &&& 255)
        kWr8 buf 4<bytes> (x >>> 8)
        kWr8 buf 5<bytes> (y &&& 255)
        kWr8 buf 6<bytes> (y >>> 8)
        let result = TouchpadHost.report policy false buf 7
        let expected = if n = 2 then TouchpadWire.partial else TouchpadWire.padFrame
        if result &&& 7L <> expected || policy.Drops <> 0 then kernelPanic "touchpad dropped event"
    packet 1 1 4 100 100
    packet 1 1 4 112 76
    packet 0 0 0 0 0
    expect rx INPUT_BTN 0 1
    expect rx INPUT_SYN 0 0
    expect rx INPUT_REL 0 16
    expect rx INPUT_REL 1 -32
    expect rx INPUT_SYN 0 0
    expect rx INPUT_BTN 0 0
    expect rx INPUT_SYN 0 0
    packet 2 0 4 112 76
    packet 0 0 1 312 76
    packet 2 0 1 276 148
    packet 0 0 4 76 148
    packet 0 0 0 0 0
    expect rx INPUT_REL 6 -1
    expect rx INPUT_REL 8 -2
    expect rx INPUT_SYN 0 0
    if endpointTryRecv rx <> NOT_READY then kernelPanic "scroll generated a click"
    packet 2 0 2 300 220
    packet 0 0 3 500 220
    packet 0 0 0 0 0
    expect rx INPUT_BTN 1 1
    expect rx INPUT_SYN 0 0
    expect rx INPUT_BTN 1 0
    expect rx INPUT_SYN 0 0
    if endpointTryRecv rx <> NOT_READY then kernelPanic "duplicate touchpad event"
    packet 1 1 4 100 100
    expect rx INPUT_BTN 0 1
    expect rx INPUT_SYN 0 0
    TouchpadHost.close policy
    expect rx INPUT_BTN 0 0
    expect rx INPUT_SYN 0 0
    // Detach follows the final held-button release and is sent only once.
    expect rx INPUT_CAP INPUT_CAP_REL_XY 0
    if endpointTryRecv rx <> NOT_READY then kernelPanic "unexpected event after touchpad detach"
    TouchpadHost.close policy
    if endpointTryRecv rx <> NOT_READY then kernelPanic "duplicate touchpad detach"
    pageFreeK buf
    testInt "touchpad" 1

let main () = runLayerTest check
