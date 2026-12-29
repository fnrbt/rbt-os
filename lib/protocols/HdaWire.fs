module HdaWire

// One instance per analog codec probe. The high byte is echoed; zero is
// never an operation, so an invocation fault cannot select a route.
let message op (payload: int64) = (int64 op <<< 56) ||| payload
let operation (word: int64) = int (word >>> 56) &&& 255
let body (word: int64) = word &&& 0x00ffffffffffffffL
let node (word: int64) shift = int (word >>> shift) &&& 63

let widget = 1
let pins = 2
let playback = 3
let capture = 4

// Widget type, digital flag and default pin device/connectivity, in NID order.
let descriptor nid kind digital dev conn =
    int64 (nid ||| (kind <<< 6) ||| (digital <<< 10) ||| (dev <<< 11) ||| (conn <<< 15))
let pinSet speaker headphone fixedMic jackMic lineIn =
    int64 (speaker ||| (headphone <<< 6) ||| (fixedMic <<< 12) ||| (jackMic <<< 18) ||| (lineIn <<< 24))

// Up to eight expanded inputs in codec order; zero pads unaddressable NIDs.
// The reply is a DAC NID, never a hardware selector index.
let outputs pin inputs = (int64 pin <<< 48) ||| inputs

// A physically reachable path: ADC <- [mixer or selector <-] input pin.
// The host retains the actual list indices and only commits observed paths.
let path mic adc via count = int64 (mic ||| (adc <<< 6) ||| (via <<< 12) ||| (count <<< 18))
let prefer = 1L
let complete = 2L
