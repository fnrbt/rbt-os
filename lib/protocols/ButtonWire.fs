module ButtonWire

// High 32 bits: tag. Low 32 bits: signed argument. No addresses or handles.
let word (tag: int) (arg: int) = (int64 tag <<< 32) ||| (int64 arg &&& 0xFFFFFFFFL)
let tag (w: int64) = int (w >>> 32)
let arg (w: int64) = int w

// Host -> driver. Notify tags carry a bit set of matching local path slots;
// the argument is the unmodified ACPI notification value.
// Keep fixed words literal: the separately linked unit needs no initializer.
let start = 0L
let ack = 0x0100000000L
let unavailable = 0x0200000000L
let found = 0x0300000001L
let missing = 0x0300000000L
let evaluatedTag = 4
let evaluated value = word evaluatedTag value
let disconnected = 0x0500000000L
let lidPath = 1
let powerPath = 2
let hidPath = 4
let fixedPowerPath = 8
let notify paths value = word (16 + paths) value
let isNotify w = tag w >= 16 && tag w < 32
let notifyPaths w = tag w - 16

// Driver -> host. Only these specific discovery and evaluation operations
// exist; there is no arbitrary ACPI method or input device selector.
let subscribe = 0x2000000000L
let findLid = 0x2100000000L
let findPower = 0x2200000000L
let findHid = 0x2300000000L
let logDevices = 0x2400000000L
let evalLid = 0x2500000000L
let evalHdem = 0x2600000000L
let receive = 0x2700000000L
let initialTag = 0x28
let logInitial value = word initialTag value
let logIgnored = 0x2900000000L
let logLid = 0x2A00000000L
let logKey = 0x2B00000000L
let logUnmapped = 0x2C00000000L
let logUnavailable = 0x2D00000000L
let stop = 0x2E00000000L

// Each published event includes a trailing SYN on the desktop endpoint.
let switchTag = 0x2F
let downTag = 0x30
let upTag = 0x31
let lidSwitch value = word switchTag value
let keyDown code = word downTag code
let keyUp code = word upTag code
