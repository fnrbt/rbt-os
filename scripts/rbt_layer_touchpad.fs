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
    let gesture = padGesture ()
    padConfigure gesture 1216 680 12 12
    let finish button n =
        if tpdFrameEnd ports gesture button n <> 0 then kernelPanic "touchpad dropped event"
    padFinger gesture 4 100 100
    finish 1 1
    padFinger gesture 4 112 76
    finish 1 1
    finish 0 0
    expect rx INPUT_BTN 0 1
    expect rx INPUT_SYN 0 0
    expect rx INPUT_REL 0 16
    expect rx INPUT_REL 1 -32
    expect rx INPUT_SYN 0 0
    expect rx INPUT_BTN 0 0
    expect rx INPUT_SYN 0 0
    padFinger gesture 4 112 76
    padFinger gesture 1 312 76
    finish 0 2
    padFinger gesture 1 276 148
    padFinger gesture 4 76 148
    finish 0 2
    finish 0 0
    expect rx INPUT_REL 6 -1
    expect rx INPUT_REL 8 -2
    expect rx INPUT_SYN 0 0
    if endpointTryRecv rx <> NOT_READY then kernelPanic "scroll generated a click"
    padFinger gesture 2 300 220
    padFinger gesture 3 500 220
    finish 0 2
    finish 0 0
    expect rx INPUT_BTN 1 1
    expect rx INPUT_SYN 0 0
    expect rx INPUT_BTN 1 0
    expect rx INPUT_SYN 0 0
    if endpointTryRecv rx <> NOT_READY then kernelPanic "duplicate touchpad event"
    testInt "touchpad" 1

let main () = runLayerTest check
