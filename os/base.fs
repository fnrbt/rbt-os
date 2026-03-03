[<AutoOpen>]
module Base

// fsc bare-metal kernel
// Runs as a UEFI application on x86-64. All hardware access via compiler intrinsics.
// No C, no assembly — pure F# compiled to native code.

// ============================================================================
// Context offsets (must match RtContext.CtxOff)
// ============================================================================

[<Literal>]
let ctxAllocPtr = 0
[<Literal>]
let ctxAllocEnd = 8
[<Literal>]
let ctxYoungFromBase = 16
[<Literal>]
let ctxYoungToBase = 24
[<Literal>]
let ctxYoungSize = 32
[<Literal>]
let ctxGcTrampoline = 72
[<Literal>]
let ctxTypeDescTable = 80
[<Literal>]
let ctxTypeDescCount = 88
[<Literal>]
let ctxStackMapTable = 96
[<Literal>]
let ctxStackMapCount = 104
[<Literal>]
let ctxFuncTableBase = 112
[<Literal>]
let ctxFuncTableCount = 120
[<Literal>]
let ctxBuiltinTableBase = 144
[<Literal>]
let ctxBuiltinTableCount = 152
[<Literal>]
let ctxFuncGcInfoBase = 176
[<Literal>]
let ctxFuncGcInfoCount = 184
[<Literal>]
let ctxCodeBaseAddr = 192
[<Literal>]
let ctxCleanerTableBase = 200
[<Literal>]
let ctxCleanerTableCount = 208
[<Literal>]
let ctxCleanerTableCap = 216

// ============================================================================
// Utility
// ============================================================================

let memzero (addr: int) (bytes: int) =
    let mutable i = 0
    while i < bytes do
        ptrWrite64 (addr + i) 0
        i <- i + 8

// ============================================================================
// Spinlock primitives (defined early so pageAlloc can use them)
// ============================================================================

// Lock addresses are 0 until perCpuInit() sets them.
// spinLock/spinUnlock are no-ops when lockAddr = 0 (before SMP init).
let mutable pageAllocLock = 0
let mutable schedLock = 0

let spinLock (lockAddr: int) =
    if lockAddr <> 0 then
        let mutable old = 1
        while old <> 0 do
            old <- cpuXchg64 lockAddr 1
            if old <> 0 then cpuPause ()

let spinUnlock (lockAddr: int) =
    if lockAddr <> 0 then
        ptrWrite64 lockAddr 0
        cpuMfence ()

// ============================================================================
// UART serial driver (COM1 at 0x3F8)
// ============================================================================

let com1 = 0x3F8

let uartInit () =
    // Disable interrupts
    portOut8 (com1 + 1) 0x00
    // Enable DLAB (set baud rate divisor)
    portOut8 (com1 + 3) 0x80
    // Set divisor = 1 (115200 baud): low byte, high byte
    portOut8 com1 0x01
    portOut8 (com1 + 1) 0x00
    // 8 bits, no parity, one stop bit (8N1), disable DLAB
    portOut8 (com1 + 3) 0x03
    // Enable FIFO, clear, 14-byte threshold
    portOut8 (com1 + 2) 0xC7
    // Set RTS/DSR
    portOut8 (com1 + 4) 0x03

let serialWait () =
    let mutable ready = 0
    while ready = 0 do
        ready <- portIn8 (com1 + 5) &&& 0x20

let putc (c: int) =
    serialWait ()
    portOut8 com1 c

let puts (arr: int[]) =
    let mutable i = 0
    while i < Array.length arr do
        let c = arr.[i]
        if c = 10 then putc 13  // \n -> \r\n
        putc c
        i <- i + 1

let putS (str: string) =
    let s = objAddr str
    let hdr = ptrRead64 s
    let byteLen = (hdr >>> 16) &&& 0xFFFF
    let mutable i = 0
    while i < byteLen do
        let c = ptrRead8 (s + 16 + i)
        if c = 10 then putc 13
        putc c
        i <- i + 1

// Decimal output (non-allocating, uses stack buffer)
let putd (v: int) =
    if v < 0 then
        putc 45  // '-'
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

// Hex output
let putx (v: int) =
    let hex = [| 48; 49; 50; 51; 52; 53; 54; 55; 56; 57; 97; 98; 99; 100; 101; 102 |]
    putc 48  // '0'
    putc 120 // 'x'
    let mutable i = 60
    while i >= 0 do
        putc hex.[(v >>> i) &&& 0xF]
        i <- i - 4

let putx32 (v: int) =
    let hex = [| 48; 49; 50; 51; 52; 53; 54; 55; 56; 57; 97; 98; 99; 100; 101; 102 |]
    putc 48
    putc 120
    let mutable i = 28
    while i >= 0 do
        putc hex.[(v >>> i) &&& 0xF]
        i <- i - 4

let putx16 (v: int) =
    let hex = [| 48; 49; 50; 51; 52; 53; 54; 55; 56; 57; 97; 98; 99; 100; 101; 102 |]
    let mutable i = 12
    while i >= 0 do
        putc hex.[(v >>> i) &&& 0xF]
        i <- i - 4

let putx8 (v: int) =
    let hex = [| 48; 49; 50; 51; 52; 53; 54; 55; 56; 57; 97; 98; 99; 100; 101; 102 |]
    putc hex.[(v >>> 4) &&& 0xF]
    putc hex.[v &&& 0xF]

let nl () = putc 13; putc 10

// Helper to avoid the printfn-no-args bug
let ioWait () =
    portIn8 0x80 |> ignore

