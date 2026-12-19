module Output

// Report the same signed 64-bit words via the JIT buffer and FSI stdout.
let store (ptr: int64) (slot: int) (value: int64) =
#if RBT_CORPUS
    ptrWrite64 (ptr + int64 slot * 8L) value
#else
    printfn "w%d %d" (ptr / 8L + int64 slot) value
#endif
