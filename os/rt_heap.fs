[<AutoOpen>]
module RtHeap

// A linked image borrows a separate moving heap; no managed pointers cross
// the call boundary. Keep the two-word closure entry record outside both
// semispaces and retire the whole window before releasing the image. The window
// is virtual: opening one commits only its tables and literals.
type ManagedWindow =
    private { Base: KPtr; Record: int64; Context: int64; Roots: int64 }

let rtManagedClose window =
    rtHeapWindowFree window.Base

let rtManagedOpenSized semispace code literalBase literalSize (initializers: int[]) =
    let cleaners = 64L
    let roots = 16L
    let bytes = 4096L + 8L + int64 literalSize + 2L * int64 semispace + cleaners * 24L + roots * 8L + 16L
    let pages = int ((bytes + 4095L) / 4096L)
    // Its first 1 MiB is guaranteed, like a process heap's.
    let window = rtHeapWindowAlloc (pages * 1<pages>) (bytesToPagesCeil ((1048576L + int64 literalSize) * 1L<bytes>))
    if kIsNull window then None
    else
        let size = int64 pages * 4096L - 16L
        let record = int64 window + size
        let ctx = Raw.heapWindowInit (int64 window) size (code + int64 literalBase) (int64 literalSize) cleaners roots
        Raw.wr64 record ctx
        Raw.wr64 (record + 8L) 0L
        let heap = { Base = window; Record = record; Context = ctx; Roots = Raw.rd64 (ctx - 80L) }
        let mutable i = 0
        while i < initializers.Length && Raw.rd64 (ctx - 168L) = 0L do
            Raw.callRaw1 (code + int64 initializers.[i]) ctx |> ignore
            Raw.wr64 (ctx + 168L) 0L // reset outer EntryRBP after <main>
            i <- i + 1
        if Raw.rd64 (ctx - 168L) = 0L then Some heap
        else
            rtManagedClose heap
            None

let rtManagedOpen code literalBase literalSize initializers =
    rtManagedOpenSized 65536 code literalBase literalSize initializers

let rtManagedRoot heap slot = Raw.rd64 (heap.Roots + int64 slot * 8L)

let rtManagedBind heap slot provider =
    Raw.wr64 (heap.Roots + int64 slot * 8L) (rtManagedRoot heap provider)

let rtManagedCollections heap = Raw.rd64 (heap.Context + int64 rtHostGcCount)

let rtManagedCall heap entry input =
    let result = Raw.callRaw3 entry heap.Record input 0L
    if Raw.rd64 (heap.Context - 168L) <> 0L then None else Some result

// Keep a large object alive across allocation-triggered collections and a
// pressure-triggered safepoint. Its size deliberately exceeds the initial
// voluntary budget but remains well within the actual semispace.
let rtNativeHeapBudgetLoad () : int64<bytes> =
    let slot = rootAlloc<int[]> ()
    let n = int (gcSemispaceBytes () / 8L<bytes>)
    let data = Array.zeroCreate<int> n
    data.[0] <- 0x12345
    data.[n - 1] <- 0x54321
    rootSet slot data
    let before = gcCollections ()
    let mutable i = 0
    while i < 256 do
        let garbage = Array.zeroCreate<int> 1024
        garbage.[0] <- i
        i <- i + 1
    let slow = gcCollections () > before
    gcPressureAdd 1048576L<bytes>
    let idle = gcIdleCollections ()
    rtGcSafePoint ()
    let kept = rootGet slot
    let ok = slow && gcIdleCollections () = idle + 1 &&
             kept.[0] = 0x12345 && kept.[n - 1] = 0x54321
    let budget = gcCollectionBudgetBytes ()
    rootFree slot
    if ok then budget else 0L<bytes>

// Native heap-policy benchmark. This runs in its own process, and deliberately
// checks survival across both an explicit and a pressure-triggered collection.
let rtNativeHeapBenchWorker () =
    let slot = rootAlloc<int[]> ()
    let data = Array.zeroCreate<int> 128
    data.[0] <- 0x12345
    data.[127] <- 0x54321
    rootSet slot data
    let before = gcCollections ()
    let t0 = Raw.rdtsc ()
    gcCollect ()
    let ticks = Raw.rdtsc () - t0
    let afterExplicit = gcCollections ()
    let kept = rootGet slot
    let valid = kept.[0] = 0x12345 && kept.[127] = 0x54321
    // One held-resource allocation above the pressure watermark forces an
    // idle collection, independent of the size of this benchmark's live set.
    let idleBefore = gcIdleCollections ()
    gcPressureAdd 1048576L<bytes>
    rtGcSafePoint ()
    let idleAfter = gcIdleCollections ()
    let collected = gcCollections ()
    let kept2 = rootGet slot
    let valid2 = kept2.[0] = 0x12345 && kept2.[127] = 0x54321
    // A second safe point with no new pressure must not repeatedly collect.
    rtGcSafePoint ()
    let stable = gcCollections () = collected
    // Measure budget growth with a retained large object, then shrink after
    // its helper frame and root have gone away. Pressure forces both samples.
    gcCollect ()
    let budgetBefore = gcCollectionBudgetBytes ()
    let capacity = gcSemispaceBytes ()
    let budgetHigh = rtNativeHeapBudgetLoad ()
    gcPressureAdd (-1048576L<bytes>)
    gcPressureAdd 1048576L<bytes>
    let shrinkIdle = gcIdleCollections ()
    rtGcSafePoint ()
    let budgetLow = gcCollectionBudgetBytes ()
    let adapted = budgetHigh > budgetBefore && budgetLow < budgetHigh &&
                  gcIdleCollections () = shrinkIdle + 1 && gcSemispaceBytes () = capacity
    putS "[MB] native heap budget-before="
    putxL (int64 budgetBefore)
    putS " budget-high="
    putxL (int64 budgetHigh)
    putS " budget-low="
    putxL (int64 budgetLow)
    putS " capacity="
    putxL (int64 capacity)
    nl ()
    putS "[MB] native heap explicit-ticks="
    putxL ticks
    putS " collections="
    putd (collected - before)
    putS " idle="
    putd (idleAfter - idleBefore)
    putS " live="
    putxL (int64 (gcLiveBytes ()))
    if valid && valid2 && afterExplicit > before && idleAfter = idleBefore + 1 && stable && adapted then
        putS " OK\n[MB] native heap done\n"
    else
        putS " FAIL\n[MB] native heap done\n"
    rootFree slot
