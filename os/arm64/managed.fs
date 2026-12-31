/// Managed workload for the arm64 kernel image: two contexts, each with its own heap and stack, switch
/// back and forth, and the heap graph that each builds from the discovered platform must survive a moving
/// collection. Runs on the managed heap, unlike virt.fs.
module ArmManaged

/// One CPU-weighted slice of the RAM load.
type LoadSlice = { Index: int; Load: int64 }

[<Literal>]
let private SliceCount = 32
// Runtime context words.
[<Literal>]
let private CtxBootInfo = -120
[<Literal>]
let private CtxCollections = -24

// Two managed contexts. Main's window is the first 6 MiB of scratch; the worker's heap and stack follow.
[<Literal>]
let private WindowBytes = 0x600000L
[<Literal>]
let private WorkerBytes = 1048576L // its heap, and its stack
[<Literal>]
let private Switches = 32L
[<Literal>]
let private MainCollectTurn = 8L
[<Literal>]
let private WorkerCollectTurn = 17L
[<Literal>]
let private Mask32 = 0xFFFFFFFFL
// Boot-info words: host inputs, then the {SP; FP; closure} save areas.
[<Literal>]
let private BootChallenge = 0x1B0<bytes>
[<Literal>]
let private BootSeed = 0x1C0<bytes>
[<Literal>]
let private SaveA = 0x800<bytes>
[<Literal>]
let private SaveB = 0x820<bytes>
// Control words, the only data the contexts exchange.
[<Literal>]
let private CtlValue = 0x840<bytes>  // request, then the new state
[<Literal>]
let private CtlTurn = 0x848<bytes>
[<Literal>]
let private CtlStatus = 0x850<bytes> // the served turn, or a negative error
// Evidence for the host.
[<Literal>]
let private EvMainCtx = 0x860<bytes>
[<Literal>]
let private EvWorkerCtx = 0x868<bytes>
[<Literal>]
let private EvMainSp = 0x870<bytes>
[<Literal>]
let private EvWorkerSp = 0x878<bytes>
[<Literal>]
let private EvMainArray = 0x880<bytes>   // before and after its collection
[<Literal>]
let private EvWorkerArray = 0x890<bytes> // before and after its collection
[<Literal>]
let private EvServed = 0x8A0<bytes>
[<Literal>]
let private EvCompleted = 0x8A8<bytes>
[<Literal>]
let private EvWorkerCollections = 0x8B0<bytes>
[<Literal>]
let private EvWorkerSum = 0x8B8<bytes>
[<Literal>]
let private EvAnswer = 0x8C0<bytes>

let private buildSlices (ramMiB: int64) (cpus: int64) : LoadSlice[] =
    let slices : LoadSlice[] = Array.zeroCreate SliceCount
    let mutable i = 0
    while i < SliceCount do
        let index = i + 1
        slices.[i] <- { Index = index; Load = ramMiB + cpus * int64 index }
        i <- i + 1
    slices

/// Sum of the loads read back from the records, or -4 when a record is wrong.
let private checkSlices (slices: LoadSlice[]) (ramMiB: int64) (cpus: int64) : int64 =
    if slices.Length <> SliceCount then -4L
    else
        let mutable ok = true
        let mutable sum = 0L
        let mutable expected = ramMiB
        let mutable i = 0
        while ok && i < SliceCount do
            let slice = slices.[i]
            expected <- expected + cpus
            ok <- slice.Index = i + 1 && slice.Load = expected
            sum <- sum + slice.Load
            i <- i + 1
        if ok then sum else -4L

/// Collect the current heap once, recording the array's address before and after at `evidence`.
/// False if it did not move.
let private collectMoves (boot: KPtr) (evidence: int<bytes>) (slices: LoadSlice[]) : bool =
    let before = int64 (kptrOfObj slices)
    kWr64 boot evidence before
    Raw.gcCollect () |> ignore
    let after = int64 (kptrOfObj slices)
    kWr64 boot (evidence + 8<bytes>) after
    before <> after

/// The second context: one reply per switch, from its own heap and stack. Never returns, and always
/// switches back; a failed check goes to main as a negative status.
let private worker (boot: KPtr) (ctxA: int64) : unit =
    let ctx = Raw.ctxBase ()
    kWr64 boot EvWorkerCtx ctx
    let ramMiB = kRd64 boot 24<bytes> / 1048576L
    let cpus = kRd64 boot 32<bytes>
    let seed = kRd64 boot BootSeed
    let slices = buildSlices ramMiB cpus
    let before = Raw.ctxRead64 CtxCollections
    let mutable served = 0L
    while true do
        let turn = served + 1L
        let moved = turn <> WorkerCollectTurn || collectMoves boot EvWorkerArray slices
        let collections = Raw.ctxRead64 CtxCollections - before
        let sum = checkSlices slices ramMiB cpus
        kWr64 boot EvWorkerCollections collections
        kWr64 boot EvWorkerSum sum
        let status =
            if Raw.ctxBase () <> ctx || kRd64 boot CtlTurn <> turn then -8L
            elif collections <> (if turn < WorkerCollectTurn then 0L else 1L) then -3L
            elif not moved then -9L
            elif sum <= 0L then -4L
            else turn
        let request = kRd64 boot CtlValue
        kWr64 boot CtlValue ((request * 33L + seed + cpus * turn) &&& Mask32)
        kWr64 boot CtlStatus status
        served <- turn
        kWr64 boot EvServed served
        Raw.processSwitch (kRaw (kAdd boot SaveB)) (kRaw (kAdd boot SaveA)) ctxA

/// Start the worker and exchange 32 requests and replies with it, collecting this heap after one of
/// them. 0, or a negative error (see main). The worker stays suspended in its last switch.
let private switchContexts (boot: KPtr) (slices: LoadSlice[]) (ramMiB: int64) (cpus: int64) : int64 =
    let window = kRd64 boot 0x90<bytes>
    if window = 0L || kRd64 boot 0x98<bytes> <> WindowBytes then -6L
    else
        let ctxA = Raw.ctxBase ()
        let heap = window + WindowBytes
        let stackFloor = heap + WorkerBytes
        let ctxB = Raw.heapWindowInit heap WorkerBytes 0L 0L 64L 16L
        if ctxB <= heap || ctxB >= stackFloor || ctxB = ctxA then -6L
        else
            // Captures only raw addresses, so nothing of this heap is shared with the copy.
            let entry : unit -> unit = fun () -> worker boot ctxA
            let copied = Raw.copyGraph entry ctxB 0L
            if copied = 0L then -7L
            else
                let saveA = kRaw (kAdd boot SaveA)
                let saveB = kRaw (kAdd boot SaveB)
                rtStackPrepare saveB stackFloor WorkerBytes ctxB copied
                kWr64 boot EvMainCtx ctxA
                let mutable state = kRd64 boot BootChallenge
                let mutable completed = 0L
                let mutable error = 0L
                while error = 0L && completed < Switches do
                    let turn = completed + 1L
                    kWr64 boot CtlValue ((state + ramMiB + turn) &&& Mask32)
                    kWr64 boot CtlTurn turn
                    kWr64 boot CtlStatus 0L
                    Raw.processSwitch saveA saveB ctxB
                    let status = kRd64 boot CtlStatus
                    if status < 0L then error <- status
                    elif status <> turn || kRd64 boot EvServed <> turn
                         || Raw.ctxBase () <> ctxA || kRd64 boot EvWorkerCtx <> ctxB
                         || kRd64 (kptrOf stackFloor) 0<bytes> <> rtStackCanary then error <- -8L
                    elif turn = MainCollectTurn && not (collectMoves boot EvMainArray slices) then
                        error <- -9L
                    elif checkSlices slices ramMiB cpus < 0L then error <- -4L
                    else
                        state <- kRd64 boot CtlValue
                        completed <- turn
                kWr64 boot EvMainSp (kRd64 boot SaveA)
                kWr64 boot EvWorkerSp (kRd64 boot SaveB)
                kWr64 boot EvCompleted completed
                kWr64 boot EvAnswer state
                error

/// (collections run <<< 32) ||| sum of the 32 loads, or a negative error: -1 no boot info,
/// -2 invalid RAM size or CPU count, -3 not exactly one collection, -4 a graph did not survive,
/// -5 a result does not fit its half, -6 bad runtime window or worker heap, -7 the worker closure was
/// not copied, -8 wrong context, turn or stack canary after a switch, -9 a collection moved nothing.
let main () : int64 =
    let bootInfo = kptrOf (Raw.ctxRead64 CtxBootInfo)
    if kIsNull bootInfo then -1L
    else
        let ramMiB = kRd64 bootInfo 24<bytes> / 1048576L
        let cpus = kRd64 bootInfo 32<bytes>
        if ramMiB <= 0L || cpus <= 0L || cpus > 65536L then -2L
        else
            let slices = buildSlices ramMiB cpus
            let before = Raw.ctxRead64 CtxCollections
            let error = switchContexts bootInfo slices ramMiB cpus // collects this heap once
            let collections = Raw.ctxRead64 CtxCollections - before
            // `slices` is live across the collection and every switch.
            let sum = checkSlices slices ramMiB cpus
            if error < 0L then error
            elif collections <> 1L then -3L
            elif sum < 0L then sum
            elif sum > 0xFFFFFFFFL || collections > 0x7FFFFFFFL then -5L
            else (collections <<< 32) ||| sum
