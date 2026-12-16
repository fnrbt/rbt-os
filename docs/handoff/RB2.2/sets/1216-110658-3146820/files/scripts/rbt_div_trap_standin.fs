// Test-only stand-in for the five names os/rt.fs takes from os/page.fs and os/base.fs, which are
// not rbt-clean yet (int32 port in progress); the same names test_rt_rbt.sh stands in, but here
// they work: a bump page allocator over the UEFI memory map (rt_boot.fs boot info) and a polled
// COM1 console (hw.fs). Goes when page.fs/base.fs compile under rbt.
[<AutoOpen>]
module DivTrapStandin

let mutable standinNext = 0L
let mutable standinEnd = 0L

let pageInit () =
    let map = int64 (bootMemMapK ())
    let dsz = int64 (int (bootMemDescBytes ()))
    let mutable bestPages = 0L
    for i in 0 .. bootMemDescCount () - 1 do
        let d = map + int64 i * dsz
        let start = Raw.rd64 (d + 8L)
        let pages = Raw.rd64 (d + 24L)
        if Raw.rd32 d = 7 && start >= 0x100000L && pages > bestPages then
            standinNext <- start
            bestPages <- pages
    standinEnd <- standinNext + bestPages * 4096L

let pageAllocContiguous (n: int) : int64 =
    let bytes = int64 n * 4096L
    if standinNext = 0L || standinNext + bytes > standinEnd then 0L
    else
        let p = standinNext
        standinNext <- standinNext + bytes
        let mutable i = 0L
        while i < bytes do
            Raw.wr64 (p + i) 0L
            i <- i + 8L
        p
let pageAlloc () : int64 = pageAllocContiguous 1
let pageAllocContiguousK (n: int) : KPtr = kptrOf (pageAllocContiguous n)
let pageFreeK (k: KPtr) : unit = ()

let putc (c: int) : unit =
    while not (uartTxReady ()) do ()
    ioWr8 uartConsole uartThr c
let putS (s: string) : unit =
    for i in 0 .. int (strByteLen s) - 1 do putc (strByteAt s i)
let nl () : unit = putc 10
let putd (v: int) : unit =
    if v < 0 then putc 45
    let n = if v < 0 then -(int64 v) else int64 v
    let mutable p = 1L
    while p <= n / 10L do p <- p * 10L
    while p > 0L do
        putc (48 + int ((n / p) % 10L))
        p <- p / 10L
let putx (v: int) : unit =
    putS "0x"
    let mutable sh = 28
    while sh >= 0 do
        let d = (v >>> sh) &&& 0xF
        putc (if d < 10 then 48 + d else 87 + d)
        sh <- sh - 4
