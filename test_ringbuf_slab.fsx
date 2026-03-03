// Test: Ring buffer + ref-counted slab buffer with cleaners

let pool : int[] = Array.zeroCreate 1024

let poolAddr (off: int) = objAddr pool + 16 + off

// Slab constants
let slabMetaOff = 0
let slabDataOff = 1024
let slotSize = 64
let maxSlots = 64
let mutable slabCount = 0

let slabInit () =
    let mutable i = 0
    while i < maxSlots do
        let m = poolAddr (slabMetaOff + i * 16)
        ptrWrite32 m (slabDataOff + i * slotSize)
        ptrWrite32 (m + 4) slotSize
        ptrWrite32 (m + 8) 0
        ptrWrite32 (m + 12) 0
        i <- i + 1
    slabCount <- maxSlots

let slabAlloc () =
    let mutable i = 0
    let mutable found = -1
    while i < slabCount do
        if found = -1 then
            let rc = ptrRead32 (poolAddr (slabMetaOff + i * 16 + 8))
            if rc = 0 then
                ptrWrite32 (poolAddr (slabMetaOff + i * 16 + 8)) 1
                found <- i
        i <- i + 1
    found

let slabIncRef (slot: int) =
    let a = poolAddr (slabMetaOff + slot * 16 + 8)
    ptrWrite32 a (ptrRead32 a + 1)

let slabDecRef (slot: int) =
    let a = poolAddr (slabMetaOff + slot * 16 + 8)
    let rc = ptrRead32 a
    if rc > 0 then ptrWrite32 a (rc - 1)

let slabRefCount (slot: int) =
    ptrRead32 (poolAddr (slabMetaOff + slot * 16 + 8))

let slabData (slot: int) =
    let off = ptrRead32 (poolAddr (slabMetaOff + slot * 16))
    poolAddr off

// Ring buffer
let ringOff = 5120
let ringDataOff = 5136
let ringCap = 256

let ringInit () =
    ptrWrite32 (poolAddr ringOff) 0
    ptrWrite32 (poolAddr (ringOff + 4)) 0
    ptrWrite32 (poolAddr (ringOff + 8)) ringCap

let ringWrite (v: int) =
    let head = ptrRead32 (poolAddr ringOff)
    let tail = ptrRead32 (poolAddr (ringOff + 4))
    let mask = ringCap - 1
    let next = (head + 1) &&& mask
    if next = tail then 0
    else
        ptrWrite32 (poolAddr (ringDataOff + head * 4)) v
        ptrWrite32 (poolAddr ringOff) next
        1

let ringRead () =
    let head = ptrRead32 (poolAddr ringOff)
    let tail = ptrRead32 (poolAddr (ringOff + 4))
    if head = tail then -1
    else
        let mask = ringCap - 1
        let v = ptrRead32 (poolAddr (ringDataOff + tail * 4))
        ptrWrite32 (poolAddr (ringOff + 4)) ((tail + 1) &&& mask)
        v

// Init
slabInit ()
ringInit ()

// --- Test 1: Ring buffer basic ---
let _ = ringWrite 42
let _ = ringWrite 99
let _ = ringWrite 7
let r1 = ringRead ()
let r2 = ringRead ()
let r3 = ringRead ()
printfn "ring: %d %d" r1 r2
printfn "ring3: %d" r3

// --- Test 2: Slab alloc + refcount ---
let s0 = slabAlloc ()
let s1 = slabAlloc ()
printfn "alloc: %d %d" s0 s1
slabDecRef s0
let s2 = slabAlloc ()
printfn "reuse: %d" s2
ptrWrite32 (slabData s1) 12345
ptrWrite32 (slabData s1 + 4) 67890
printfn "data: %d %d" (ptrRead32 (slabData s1)) (ptrRead32 (slabData s1 + 4))
slabDecRef s1
slabDecRef s2

// --- Test 3: Cleaner with slabDecRef callback ---
// First check: simple cleaner works
let mutable fired1 = 0
let test1 () =
    let obj = (1, 2)
    registerCleaner obj (fun () -> fired1 <- fired1 + 1)
    ()
test1 ()

let rec build n acc = if n = 0 then acc else build (n-1) (n :: acc)
let mutable gcTotal = 0
let mutable gcR = 0
while gcR < 50 do
    let xs = build 10000 []
    let s = List.fold (fun a x -> a + x) 0 xs
    gcTotal <- gcTotal + s
    gcR <- gcR + 1
printfn "simple_cleaner: %d" fired1

// Now test with slabDecRef callback
let mutable fired2 = 0
let test2 () =
    let slot = slabAlloc ()
    let h = [| slot |]
    registerCleaner h (fun () ->
        fired2 <- fired2 + 1
        slabDecRef slot)
    slabIncRef slot  // extra ref so we can check
    slot

let testSlot = test2 ()
printfn "before_gc: slot=%d rc=%d" testSlot (slabRefCount testSlot)

let mutable gcR2 = 0
printfn "starting_gc_pressure"
while gcR2 < 50 do
    let xs = build 10000 []
    let s = List.fold (fun a x -> a + x) 0 xs
    gcTotal <- gcTotal + s
    gcR2 <- gcR2 + 1
    if gcR2 = 1 then printfn "gc_round_1"
    else ()
    if gcR2 = 10 then printfn "gc_round_10"
    else ()

printfn "slab_cleaner: %d rc=%d" fired2 (slabRefCount testSlot)
slabDecRef testSlot

// --- Test 4: Send through ring ---
let doSend () =
    let slot = slabAlloc ()
    let h = [| slot |]
    registerCleaner h (fun () -> slabDecRef slot)
    ptrWrite32 (slabData slot) 51966
    ptrWrite32 (slabData slot + 4) 47806
    slabIncRef slot
    let _ = ringWrite slot
    slot

let sent = doSend ()
printfn "sent: %d rc=%d" sent (slabRefCount sent)

let mutable gcR3 = 0
while gcR3 < 50 do
    let xs = build 10000 []
    let s = List.fold (fun a x -> a + x) 0 xs
    gcTotal <- gcTotal + s
    gcR3 <- gcR3 + 1

let rcAfterGc = slabRefCount sent
printfn "after_gc: rc=%d" rcAfterGc

let recv = ringRead ()
let p1 = ptrRead32 (slabData recv)
let p2 = ptrRead32 (slabData recv + 4)
printfn "recv: %d %d" recv p1
slabDecRef recv
printfn "final_rc: %d" (slabRefCount recv)
printfn "PASS"
