module AmdDisplayWire

// No addresses cross this boundary. BAR facts describe only size, type and
// whether firmware assigned a positive base. Replies echo the operation.
let message op (value: int64) = (int64 op <<< 56) ||| value
let operation (word: int64) = int (word >>> 56) &&& 255
let body (word: int64) = word &&& 0x00ffffffffffffffL
let dword (value: int) = int64 value &&& 0xffffffffL

let identify = 1
let bar0 = 2
let bar2 = 3
let bar5 = 4
let memory = 5
let fbBase = 6
let fbTop = 7
let bar size assigned mem wide prefetch =
    size ||| (if assigned then 1L <<< 52 else 0L) ||| (if mem then 1L <<< 53 else 0L) |||
    (if wide then 1L <<< 54 else 0L) ||| (if prefetch then 1L <<< 55 else 0L)
let readiness mib ready = dword mib ||| (if ready then 1L <<< 32 else 0L)

// A sequential, little-endian snapshot of exactly the declared binary.
// Only boot discovery authorizes subsequent ROM probing (GC + SMUIO).
let capture = 8
let bootCapture = 9
let data = 10
let finish = 11
let maxSize = 10240
let chunk off word = (int64 off <<< 32) ||| dword word
