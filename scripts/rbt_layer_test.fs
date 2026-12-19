module RbtLayerTest

let testInt64 (label: string) (value: int64) =
    putS "LAYER "
    putS label
    putc 32
    if value < 0L then
        putc 45
        // Split before negating so even Int64.MinValue can be printed.
        let q = -(value / 10L)
        if q > 0L then putdU q
        putc (48 + int (-(value % 10L)))
    else putdU value
    putS "\n"

let testInt label (value: int) = testInt64 label (int64 value)

let layerScratch size =
    let p = kScratch size
    if kIsNull p then kernelPanic "layer test scratch allocation"
    p

// Drain through real contiguous allocation. Each retained run holds its own
// link and size in its first page; this never allocates from a GC heap.
let holdPages (pool: PagePool) =
    let mutable head = kptrNull
    let mutable count = 1 <<< 15
    while count > 0 do
        let run = pagePoolAllocK pool (count * 1<pages>) 1<pages>
        if run = kptrNull then count <- count >>> 1
        else
            kWrPtr run 0<bytes> head
            kWr32 run 8<bytes> count
            head <- run
    head

let releasePages pool head =
    let mutable run = head
    while run <> kptrNull do
        let next = kRdPtr run 0<bytes>
        let count = kRd32 run 8<bytes> * 1<pages>
        if not (pagePoolFreeK pool run count) then kernelPanic "layer test retained allocation"
        run <- next

let runLayerTestWithPool (check: PagePool -> unit) : int64 =
    uartInit ()
    putS "\n"
    if pageMapCount () = 0 then kernelPanic "layer test has no UEFI memory map"
    let pool = pageInit ()
    rtMemoryInit pool
    nativeExceptionsInit ()
    check pool
    // QEMU isa-debug-exit maps 0x10 to exit status 33.
    Raw.out32 0xF4 0x10
    0L

let runLayerTest (check: unit -> unit) = runLayerTestWithPool (fun _ -> check ())
