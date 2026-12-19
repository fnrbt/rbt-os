module RbtLayerDev

open RbtLayerTest

// Compile the BAR/MSI-X path without reconfiguring a device.
let devTypeCheckOnly (b: Bdf) =
    let r = pciBarOf b 2
    let m = barMap r
    let k = barMapMem r
    if barIsIo r then ioWr8 (barPort r) 0<regoff> 1
    msixOn b |> ignore
    msixSetVector b 0 (0x40 * 1<vector>) 0
    int (int64 (barBytes r)) + msixCount b + regRd32 m 0<regoff> + kRd32 k 0<bytes> + (if barPrefetch r then 1 else 0) + int (int64 (barPhys r))

let checkTableInitFailure pool =
    // Hold actual live allocations until there is room for a buffer but not its table.
    let p = pagePoolAllocK pool 1<pages> 1<pages>
    if kIsNull p then kernelPanic "DMA test needs a free page"
    let held = holdPages pool
    if not (pagePoolFreeK pool p 1<pages>) then kernelPanic "DMA test pressure setup"
    let d = dmaPagesTry 1<pages>
    testInt "INIT_VALID" (if dmaBufValid d then 1 else 0)
    testInt "INIT_FREE" (pagePoolFreeCount pool)
    releasePages pool held

let check pool =
    checkTableInitFailure pool

    // Set up the table before holding every run except the two-page dirty run.
    if kIsNull (lyrDevBufTabK ()) then kernelPanic "DMA test table setup"
    let dirty = pagePoolAllocK pool 2<pages> 1<pages>
    if kIsNull dirty then kernelPanic "DMA test needs two contiguous pages"
    let held = holdPages pool
    kFill32 dirty 2048 0x35CA9E0F
    if not (pagePoolFreeK pool dirty 2<pages>) then kernelPanic "DMA test dirty run release"
    let d1 = dmaPages 2<pages>
    releasePages pool held
    let k1 = dmaBufK d1
    testInt "A" (int d1)
    testInt "B" (int (dmaBufBytes d1))
    testInt "C" (if int64 (dmaBufDma d1) = int64 k1 && int64 k1 % 4096L = 0L then 1 else 0)
    testInt "D" (int (int64 (dmaBufAt d1 100L<bytes>) - int64 (dmaBufDma d1)))
    let zero = layerScratch 8192<bytes>
    testInt "ZERO_REUSED" (if k1 = dirty && kEq k1 zero 8192<bytes> then 1 else 0)
    kWr32 k1 8188<bytes> 77
    let d2 = dmaPages 1<pages>
    testInt "E" (int d2 * 10 + kRd32 (dmaBufK d2) 0<bytes>)
    dmaWrAddrAt d2 3 (dmaOfDevice 0x1_2345_0000L)
    testInt "F" (int (kRd64 (dmaBufK d2) 24<bytes> >>> 16))
    let rk = ringSlotK d2 16<bytes> 5
    testInt "G" (int (kDiff rk (dmaBufK d2)))
    ringPublish32 d2 16<bytes> 5 12<bytes> 0x81
    testInt "H" (kRd32 rk 12<bytes>)
    testInt "I" (int (int64 (ringSlotDma d2 16<bytes> 2) - int64 (dmaBufDma d2)))
    testInt "LAST_WORD" (kRd32 k1 8188<bytes>)

    let beforeFree = pagePoolFreeCount pool
    dmaFree d1
    testInt "RECLAIMED" (pagePoolFreeCount pool - beforeFree)
    let d3 = dmaPages 1<pages>
    testInt "J" (int d3)
    let beforeOom = pagePoolFreeCount pool
    let tooLarge = dmaPagesTry ((beforeOom + 1) * 1<pages>)
    testInt "K" (if dmaBufValid tooLarge then 1 else 0)
    testInt "OOM_LEAK" (beforeOom - pagePoolFreeCount pool)

    // d2 and d3 already occupy two slots. Fill the rest, then force rollback of two pages.
    for _ in 3 .. lyrDevBufMax - 1 do dmaPages 1<pages> |> ignore
    let beforeFull = pagePoolFreeCount pool
    let full = dmaPagesTry 2<pages>
    testInt "FULL_VALID" (if dmaBufValid full then 1 else 0)
    testInt "FULL_LEAK" (beforeFull - pagePoolFreeCount pool)

let main () = runLayerTestWithPool check
