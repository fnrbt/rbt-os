module VnetWire

// One conversation per worker. Only device observations and bounded plans
// cross the boundary; no PCI identity, ring, interrupt or DMA handles.
let message op (payload: int64) = (int64 op <<< 56) ||| payload
let operation (word: int64) = int (word >>> 56) &&& 255
let body (word: int64) = word &&& 0x00ffffffffffffffL
let flag yes = if yes then 1L else 0L

let configure = 1
let negotiated = 2
let msixResult = 3
let intxResult = 4
let queues = 5
let driverStatus = 6
let registered = 7
let stopping = 8
let unregistered = 9

let mac = 0x20
let status = 0x10000
let plan header low high = int64 low ||| (int64 high <<< 32) ||| (int64 header <<< 40)
let headerOf (v: int64) = int (v >>> 40)
let highOf (v: int64) = int (v >>> 32) &&& 255
let features low ok = (int64 low &&& 0xffffffffL) ||| (flag ok <<< 32)
let queueSizes rx tx = int64 rx ||| (int64 tx <<< 16)

let tryMsix = 1L
let tryIntx = 2L
let setupQueues = 3L
let serve = 4L
let restart = 5L
