[<AutoOpen>]
module RtHeap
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
