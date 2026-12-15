// Minimal UEFI test for ptrWrite32/ptrRead32 bug

let com1 = 0x3F8

let uartInit () =
    portOut8 (com1 + 1) 0x00
    portOut8 (com1 + 3) 0x80
    portOut8 com1 0x01
    portOut8 (com1 + 1) 0x00
    portOut8 (com1 + 3) 0x03
    portOut8 (com1 + 2) 0xC7
    portOut8 (com1 + 4) 0x0B

let putc (c: int) =
    let mutable ready = 0
    while ready = 0 do
        ready <- portIn8 (com1 + 5) &&& 0x20
    portOut8 com1 c

let puts (arr: int array) =
    let mutable i = 0
    while i < arr.Length do
        putc arr.[i]
        i <- i + 1

let nl () = putc 10

let putd (v: int) =
    if v < 0 then
        putc 45
        let mutable n = 0 - v
        let buf = Array.zeroCreate 20
        let mutable len = 0
        while n > 0 do
            buf.[len] <- 48 + (n - (n / 10) * 10)
            n <- n / 10
            len <- len + 1
        if len = 0 then putc 48
        else
            let mutable j = len - 1
            while j >= 0 do
                putc buf.[j]
                j <- j - 1
    else if v = 0 then putc 48
    else
        let buf = Array.zeroCreate 20
        let mutable n = v
        let mutable len = 0
        while n > 0 do
            buf.[len] <- 48 + (n - (n / 10) * 10)
            n <- n / 10
            len <- len + 1
        let mutable j = len - 1
        while j >= 0 do
            putc buf.[j]
            j <- j - 1

let putx8 (v: int) =
    let hi = (v >>> 4) &&& 0xF
    let lo = v &&& 0xF
    putc (if hi < 10 then 48 + hi else 87 + hi)
    putc (if lo < 10 then 48 + lo else 87 + lo)

let putx32 (v: int) =
    putx8 ((v >>> 24) &&& 0xFF)
    putx8 ((v >>> 16) &&& 0xFF)
    putx8 ((v >>> 8) &&& 0xFF)
    putx8 (v &&& 0xFF)

// Ring buffer ops using ptrWrite32/ptrRead32 on raw memory
let rbWrite (rb: int) (value: int) =
    let head = ptrRead32 rb
    let cap = ptrRead32 (rb + 8)
    let mask = cap - 1
    let nextHead = (head + 1) &&& mask
    let tail = ptrRead32 (rb + 4)
    if nextHead = tail then 0
    else
        ptrWrite32 (rb + 16 + head * 4) value
        ptrWrite32 rb nextHead
        1

let rbRead (rb: int) =
    let head = ptrRead32 rb
    let tail = ptrRead32 (rb + 4)
    if head = tail then -1
    else
        let cap = ptrRead32 (rb + 8)
        let mask = cap - 1
        let v = ptrRead32 (rb + 16 + tail * 4)
        ptrWrite32 (rb + 4) ((tail + 1) &&& mask)
        v

// --- Init ---
uartInit ()

// Use a heap array's raw memory as backing store
let backing : int array = Array.zeroCreate 200
let mem = objAddr backing + 16

// Init ring: head=0, tail=0, cap=16
ptrWrite32 mem 0
ptrWrite32 (mem + 4) 0
ptrWrite32 (mem + 8) 16
ptrWrite32 (mem + 12) 0

// Test 1: Write and read WITHOUT DU type
let _ = rbWrite mem 100
let _ = rbWrite mem 200

let v1 = rbRead mem
let v2 = rbRead mem
puts [| 84; 49; 58; 32 |]  // "T1: "
putd v1
putc 32
putd v2
nl ()

// --- Define DU ---
type Simple = Foo of int | Bar

// Test 2: Write and read AFTER DU type (same mem)
// Reset ring
ptrWrite32 mem 0
ptrWrite32 (mem + 4) 0

let _ = rbWrite mem 300
let _ = rbWrite mem 400

let v3 = rbRead mem
let v4 = rbRead mem
puts [| 84; 50; 58; 32 |]  // "T2: "
putd v3
putc 32
putd v4
nl ()

// Test 3: Inline ring ops after DU (no function call)
ptrWrite32 mem 0
ptrWrite32 (mem + 4) 0

// Inline write 500
let ih0 = ptrRead32 mem
ptrWrite32 (mem + 16 + ih0 * 4) 500
ptrWrite32 mem ((ih0 + 1) &&& 15)

// Inline write 600
let ih1 = ptrRead32 mem
ptrWrite32 (mem + 16 + ih1 * 4) 600
ptrWrite32 mem ((ih1 + 1) &&& 15)

// Check state
let chk_h = ptrRead32 mem
let chk_t = ptrRead32 (mem + 4)
puts [| 84; 51; 58; 32 |]  // "T3: "
puts [| 104; 61 |]  // "h="
putd chk_h
puts [| 32; 116; 61 |]  // " t="
putd chk_t
putc 32

// Inline read
let rd_h = ptrRead32 mem
let rd_t = ptrRead32 (mem + 4)
let rd_v = ptrRead32 (mem + 16 + rd_t * 4)
ptrWrite32 (mem + 4) ((rd_t + 1) &&& 15)
putd rd_v
putc 32

// Check state after read
let chk2_h = ptrRead32 mem
let chk2_t = ptrRead32 (mem + 4)
puts [| 104; 61 |]  // "h="
putd chk2_h
puts [| 32; 116; 61 |]  // " t="
putd chk2_t
nl ()

// Done
puts [| 68; 111; 110; 101; 10 |]  // "Done\n"
let rec halt () = cpuHlt (); halt ()
halt ()
