module Int32Prelude

#if ADDR64
let addr64 = 1L
#else
let addr64 = 0L
#endif

// --run provides a raw buffer address without relying on a managed array header.
let main (addr: int64) : int =
    ptrWrite32 addr 0x12345678
    let v : int = ptrRead32 addr
    ptrWrite64 (addr + 8L) 0x1122334455667788L
    let w : int64 = ptrRead64 (addr + 8L)
    ptrWrite8 (addr + 4L) 0xAB
    let b : int = ptrRead8 (addr + 4L)
    let t : int64 = cpuRdtsc ()
    ptrWrite64 (addr + 16L) (int64 v)
    ptrWrite64 (addr + 24L) w
    ptrWrite64 (addr + 32L) (int64 b)
    ptrWrite64 (addr + 40L) addr64
    ptrWrite32 addr 0xFFFFFFFF
    let neg : int = ptrRead32 addr
    ptrWrite64 (addr + 48L) (int64 neg)
    ptrWrite64 (addr + 56L) (int64 (neg + 1))
    ptrWrite32 addr 0x80000000
    let min : int = ptrRead32 addr
    ptrWrite64 (addr + 64L) (if min < 0 then int64 min else 0L)
    if t = 0L then 1 else 0
