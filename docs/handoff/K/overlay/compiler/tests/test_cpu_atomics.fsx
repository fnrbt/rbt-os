// cpuCmpxchg64 (lock cmpxchg, returns the old value) and cpuReadFlags (RFLAGS)
let buf = Array.zeroCreate<int64> 2
let a = objAddr buf + 16
ptrWrite64 a 5
let mutable fails = 0
let check name got want =
    if got <> want then
        printfn "FAIL %s: got %d want %d" name got want
        fails <- fails + 1
check "cas hit old" (cpuCmpxchg64 a 5 9) 5
check "cas hit mem" (ptrRead64 a) 9
check "cas miss old" (cpuCmpxchg64 a 5 7) 9
check "cas miss mem" (ptrRead64 a) 9
let mutable e = 9
let mutable d = -1
check "cas vars old" (cpuCmpxchg64 a e d) 9
check "cas vars mem" (ptrRead64 a) -1
// a CAS spin loop: increment 1000 times
ptrWrite64 a 0
for i in 1 .. 1000 do
    let mutable ok = false
    while not ok do
        let v = ptrRead64 a
        ok <- cpuCmpxchg64 a v (v + 1) = v
check "cas loop" (ptrRead64 a) 1000
let f = cpuReadFlags ()
check "flags bit1" (f &&& 2) 2
check "flags IF (user mode)" (f &&& 0x200) 0x200
if fails = 0 then printfn "cpu atomics ok" else failwithf "%d check(s) failed" fails
