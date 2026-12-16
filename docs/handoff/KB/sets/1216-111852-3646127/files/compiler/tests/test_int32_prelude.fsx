// fsc --int32 prelude (P2a): the int32 signatures of os/rbt_prelude.fs and the
// ADDR64 define. Run with `fsc --int32`; without it this does not type-check.
let buf = Array.zeroCreate<int64> 4
let a : int64 = objAddr buf + 16L
ptrWrite32 a 0x12345678
let v : int = ptrRead32 a
ptrWrite64 (a + 8L) 0x1122334455667788L
let w : int64 = ptrRead64 (a + 8L)
ptrWrite8 (a + 4L) 0xAB
let b : int = ptrRead8 (a + 4L)
#if ADDR64
let defined = 1
#else
let defined = 0
#endif
let t : int64 = cpuRdtsc ()
if v <> 0x12345678 then failwith "ptrRead32"
if w <> 0x1122334455667788L then failwith "ptrRead64"
if b <> 0xAB then failwith "ptrRead8"
if defined <> 1 then failwith "ADDR64 not defined"
if t = 0L then failwith "cpuRdtsc"
// P2b: ptrRead32 is the raw 32-bit pattern as an int32
ptrWrite32 a 0xFFFFFFFF
let neg : int = ptrRead32 a
if neg <> -1 then failwith "ptrRead32 0xFFFFFFFF <> -1"
if neg + 1 <> 0 then failwith "ptrRead32 arithmetic"
ptrWrite32 a 0x80000000
if ptrRead32 a >= 0 then failwith "ptrRead32 0x80000000 not negative"
printfn "int32 prelude ok"
