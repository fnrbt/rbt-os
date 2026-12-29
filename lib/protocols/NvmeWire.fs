module NvmeWire

// One session per controller probe or reset. Zero payload means rejection;
// a missing operation echo (including a runtime fault) is never a plan.
let message op (payload: int64) = (int64 op <<< 56) ||| payload
let operation (word: int64) = int (word >>> 56) &&& 255
let body (word: int64) = word &&& 0x00ffffffffffffffL
let field (word: int64) shift mask = int (word >>> shift) &&& mask
let capabilities = 1
let controller = 2
let selectFormat = 3
let geometry = 4

// CAP through MPSMIN. The host checks both halves for disconnect first.
let capFields cap = cap &&& 0x000fffffffffffffL
let queuePlan depth stride timeoutUs = int64 depth ||| (int64 stride <<< 7) ||| (int64 timeoutUs <<< 18)
let depthOf plan = field plan 0 127
let strideOf plan = field plan 7 2047
let timeoutOf plan = field plan 18 0x7ffffff

let identify mpsMin mdts nn vwc =
    (int64 nn &&& 0xffffffffL) ||| (int64 mdts <<< 32) ||| (int64 vwc <<< 40) ||| (int64 mpsMin <<< 48)
let limits maxBytes scan cache = int64 maxBytes ||| (int64 scan <<< 18) ||| (int64 cache <<< 25)
let bytesOf plan = field plan 0 0x3ffff
let scanOf plan = field plan 18 127
let cacheOf plan = field plan 25 1

// Select returns the one-based LBAF slot. Only that slot may be committed.
let formats flbas nlbaf = int64 flbas ||| (int64 nlbaf <<< 8)
let descriptor slot lbaf = (int64 lbaf &&& 0xffffffffL) ||| (int64 slot <<< 32)
let blocks size count = int64 size ||| (int64 count <<< 13)
let sizeOf plan = field plan 0 8191
let countOf plan = field plan 13 511
