module Ps2Wire

// Host -> driver. No addresses, IRQ numbers, raw port operations or endpoints.
let start translate limit = 0x100L ||| (if translate then 8L else 0L) ||| int64 (limit + 1)
let result value = 0x200L + int64 (value + 1)
let keyByte value = 0x400L + int64 value
let mouseByte value = 0x500L + int64 value
let keyLost = 0x600L
let mouseLost = 0x601L
let suspend = 0x602L
let resume = 0x603L

// Driver -> host. Each capability is a bounded transaction on the wired
// controller. In particular there is no write-output-port/reset-machine op.
let testController = 1L
let resetKeyboard = 2L
let configure = 3L
let resetMouse = 4L
let identifyWheel = 5L
let identifyExplorer = 6L
let enableTilt = 7L
let restoreRate = 8L
let enableMouse = 9L
let disableMouse = 10L
let quiesce = 11L
let failed = 12L
let ready id = 16L + int64 (id + 1)
let idle = 0L
let key usage pressed = 0x10000L ||| (int64 pressed <<< 15) ||| int64 usage
// One complete packet. Signed axes cover the nine-bit PS/2 range, including
// inverted Y = +256. Keep button edges and SYN in the publishing adapter.
let pointer dx dy wheel horizontal buttons =
    (1L <<< 40) ||| (int64 dx &&& 1023L) ||| ((int64 dy &&& 1023L) <<< 10) |||
    ((int64 wheel &&& 1023L) <<< 20) ||| (if horizontal then 1L <<< 30 else 0L) ||| (int64 buttons <<< 31)
let axis (w: int64) shift = (int ((w >>> shift) &&& 1023L) ^^^ 512) - 512
