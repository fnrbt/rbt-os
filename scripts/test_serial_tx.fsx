// dotnet fsi --define:ADDR64 --define:RBT scripts/test_serial_tx.fsx
#load "../os/rbt_prelude.fs" "vheap_host.fs"
boot ()
#load "../os/rc_attrs.fs" "../os/units.fs" "../os/raw.fs" "../os/addr.fs" "../os/arch/x64/hw.fs" "../os/arch/x64/pci.fs" "../os/time.fs" "../os/hw.fs"
#load "../os/mem.fs" "../os/arch/x64/stubs.fs" "../os/rt_str.fs" "../os/base.fs"

let check reason ok = if not ok then failwith reason
let drain () =
    let mutable sent = serialDrain 16
    while sent <> -1 do
        check "unbounded or stalled drain on a ready UART" (sent > 0 && sent <= 512)
        sent <- serialDrain 16
let logTail n =
    System.String(Array.init n (fun i ->
        char (kRd8 logRingBase (((int logRingPos - n + i) &&& (logRingSize - 1)) * 1<bytes>))))

// Exercise split reads as well as writes in the same MMU model the raw
// rings use (a normal line can start at any byte in a page).
memFill32 0x1800FFFL 0x12345678 2
memCopyWords 0x1802FFDL 0x1800FFFL 1
check "split word move" (ptrRead64 0x1802FFDL = 0x1234567812345678L)

putS "early\n"
check "early output requires a worker" (console.ToString() = "early\r\n")
putcLineInit kptrNull (kptrOf 0x1000000L)
let cell = kptrOf 0x1100000L
logRingPosSlot <- kptrOf 0x1101000L
putcSmp <- 1
logRingSmp <- 1
serialStart ()
console.Clear() |> ignore
check "empty worker cannot park" (serialPark cell && kRd64 cell 0<bytes> = 3L)
let reader = kptrOf 0x1100080L
gpuLogTail <- logRingPos
kWr64 reader 0<bytes> 3L
logArmReader reader
check "idle console woke without output" (kRd64 reader 0<bytes> = 3L)
// Wake after arming but before yield; a second producer must not overwrite
// the wake. Exercise the guest outer lock with interrupts already disabled.
cpu <- 1
interrupts <- false
putcLineAcquire ()
putS "partial"
putFlush ()
putcLineRelease ()
check "nested writer enabled IRQs" (not interrupts)
interrupts <- true
cpu <- 0
putS "other\n"
check "lost producer wake" (kRd64 cell 0<bytes> = 1L)
check "lost console wake" (kRd64 reader 0<bytes> = 1L)
kWr64 reader 0<bytes> 3L
logArmReader reader
check "missed line before arm" (kRd64 reader 0<bytes> = 1L)
check "parked after racing enqueue" (not (serialPark cell))
let expected = "partial\r\nother\r\n"
check "synchronous UART or lost IRQ state" (console.Length = 0 && interrupts)
check "log delayed behind UART" (logTail expected.Length = expected)
drain ()
check "open-line separation or ordering lost" (console.ToString() = expected)
console.Clear() |> ignore

// Cross both ring boundaries repeatedly without loss, then stall the
// consumer until overflow. No truncated record or missing gap notification.
let line = System.String('x', 97)
let wire = line + "\r\n"
for _ in 1..8 do
    for _ in 1..100 do putS line; nl ()
    drain ()
check "serial wrap corrupted a line" (console.ToString() = String.replicate 800 wire)
console.Clear() |> ignore
for _ in 1..800 do putS line; nl ()
putS "newest\n"
check "wire overflow affected persistent log" (logTail 8 = "newest\r\n" && kRd64 logRingPosSlot 0<bytes> = int64 logRingPos)
drain ()
let burst = console.ToString()
let marker = "\r\n[UART] dropped output\r\n"
let gap = burst.IndexOf(marker, System.StringComparison.Ordinal)
check "overflow failed to preserve whole records" (gap > 0 && burst.Substring(0, gap) = String.replicate (gap / wire.Length) wire)
let suffix = burst.Substring(gap + marker.Length)
check "partial record after gap" (suffix = "" || suffix = "newest\r\n")
console.Clear() |> ignore
putS "recovered\n"
drain ()
check "queue did not recover" (console.ToString() = "recovered\r\n")
console.Clear() |> ignore
uartBusy <- true
putS "S5 prepared\n"
check "busy UART advanced the queue" (serialDrain 1 = 0 && console.Length = 0)
interrupts <- false
serialFlushTerminal ()
check "stalled terminal wrote to a full FIFO" (console.Length = 0)
uartBusy <- false
putS "poweroff\n"
serialFlushTerminal ()
check "terminal lost pending output" (console.ToString() = "S5 prepared\r\npoweroff\r\n" && serialDrain 1 = -1 && not interrupts)
putcLineAcquire ()
panicActive <- 1
putS "panic\n"
check "panic blocked behind the lock or worker" (console.ToString().EndsWith "panic\r\n")
putcLineRelease ()
printfn "PASS: asynchronous serial, log publication, wake, wrap, overflow and panic"
