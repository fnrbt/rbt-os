module RbtSmpGcSoak

let private worker (id: int) =
    // Only allocation slow paths may collect in this process. Yielding and
    // sleeping must not turn a missing allocation-triggered GC into a pass.
    gcDisableIdle ()
    let keep : int[][] = Array.zeroCreate 32
    let anchor = Array.zeroCreate<int> 128
    anchor.[0] <- id + 1
    anchor.[127] <- ~~~id
    let batchBytes = 2L * gcSemispaceBytes ()
    let initialCollections = gcCollections ()
    let mutable previousCollections = initialCollections
    let mutable n = 0
    let mutable batches = 0L
    let mutable nextReport = deadlineInUs 1000000L<us>
    while true do
        let mutable allocated = 0L<bytes>
        while allocated < batchBytes do
            let length = 128 + (n &&& 127)
            let data = Array.zeroCreate<int> length
            data.[0] <- n
            data.[length - 1] <- ~~~n
            keep.[n &&& 31] <- data
            allocated <- allocated + int64 length * 4L<bytes>
            n <- n + 1
            if (n &&& 63) = 0 then syncUntil Never (deadlineInUs 200L<us>) |> ignore
            elif (n &&& 7) = 0 then yield_ ()

        let cpu = cpuIndex ()
        if cpu <> id % 4 then kernelPanic "SMP GC worker on wrong CPU"
        let collections = gcCollections ()
        if collections <= previousCollections then kernelPanic "SMP GC batch did not collect"
        if anchor.[0] <> id + 1 || anchor.[127] <> ~~~id then kernelPanic "SMP GC lost permanent survivor"
        for age in 1 .. keep.Length do
            let stamp = n - age
            let data = keep.[stamp &&& 31]
            if data.[0] <> stamp || data.[127 + (stamp &&& 127)] <> ~~~stamp then
                kernelPanic "SMP GC corrupted rotating survivors"
        previousCollections <- collections
        batches <- batches + 1L
        if deadlinePassed nextReport then
            putS "[SMP-GC] worker="; putd id
            putS " cpu="; putd cpu
            putS " batches="; putdU batches
            putS " collections="; putd (collections - initialCollections); nl ()
            nextReport <- deadlineInUs 1000000L<us>

let start () =
    if smpCpusOnline <> 4 then kernelPanic "SMP GC needs four CPUs"
    let key = fwcfgFind "opt/fsc/smp-gc-soak"
    if key = 0 then kernelPanic "SMP GC missing worker configuration"
    fwcfgSel key
    let churn = fwcfgByte () - 0x30
    if churn < 2 || churn > 9 then kernelPanic "SMP GC invalid worker configuration"
    for id in 0 .. 2 * churn - 1 do
        let pid = spawnWith "gc-soak" (id % 4) (heapSize 262144L<bytes>) 0L<bytes> id worker
        if pid = 0<pid> then kernelPanic "SMP GC worker spawn"
