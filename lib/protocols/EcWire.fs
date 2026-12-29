module EcWire

// No controller ports, ACPI handles or buffer references cross this link.
let capacity = 64
let enqueue code = 0x100L ||| int64 code
let delivered code = 0x200L ||| int64 code
let discard = 0x300L
let route registered service usableGpe =
    0x400L ||| (if registered then 1L else 0L) ||| (if service then 2L else 0L) ||| (if usableGpe then 4L else 0L)
let disabled = 0L
let viaAcpi = 1L
let viaSci = 2L
let region address bits = 0x50000L ||| (int64 address <<< 8) ||| int64 bits

// Every successful queue operation returns a snapshot of the new front.
let snapshot count front = (int64 count <<< 8) ||| int64 front
let depth (state: int64) = int (state >>> 8)
let front (state: int64) = int state &&& 255
let valid state =
    state = 0L || (state >= 0x101L && state <= snapshot capacity 254 && front state > 0 && front state < 255)
