/// Managed EL0 lifecycle linked into each role image. Each entry supplies its own turn function and
/// expected role. A private graph must survive two preemptions, one moving collection between them,
/// and every blocking call through exit.
module ArmUserManaged

type Entry = { Index: int; Word: int64 }

[<Literal>]
let private EntryCount = 32
[<Literal>]
let private Mask32 = 0xFFFFFFFFL
// Runtime context words.
[<Literal>]
let private CtxBootInfo = -120
[<Literal>]
let private CtxCollections = -24

let private dataAddress (boot: KPtr) = kRaw boot - int64 ArmUserTask.LaunchOffset

// Boot-info words, private to this process. The kernel writes the tag, seed, preemption count and rendezvous.
[<Literal>]
let private BootTag = 0<bytes>
[<Literal>]
let private BootSeed = 8<bytes>
[<Literal>]
let private BootPreemptions = 16<bytes> // preemptions of managed code that saw the heartbeat advance
[<Literal>]
let private BootHeartbeat = 24<bytes>   // 32-bit
[<Literal>]
let private EvCtx = 32<bytes>
[<Literal>]
let private EvArrayBefore = 40<bytes>
[<Literal>]
let private EvArrayAfter = 48<bytes>
[<Literal>]
let private EvCollections = 56<bytes>
[<Literal>]
let private EvResult = 64<bytes>        // cleared by a valid launch, nonzero only on success
[<Literal>]
let private EvPhase = 72<bytes>         // 1 and 2: waiting for a preemption, 3: IPC
[<Literal>]
let private BootRendezvous = 80<bytes>  // 0, then 1 once both processes may start IPC
[<Literal>]
let private BootBridge = 88<bytes>      // code address of the system call bridge
[<Literal>]
let private EvIpcResult = 96<bytes>     // the hash again, stored just before exit; 0 until then

let private expectedWord (tag: int64) (seed: int64) (index: int) : int64 =
    (seed + tag * int64 index) &&& Mask32

let buildGraph (tag: int64) (seed: int64) : Entry[] =
    let graph : Entry[] = Array.zeroCreate EntryCount
    let mutable i = 0
    while i < EntryCount do
        let index = i + 1
        graph.[i] <- { Index = index; Word = expectedWord tag seed index }
        i <- i + 1
    graph

/// Nonzero 32-bit hash of the words read back from the records, or 0 when the graph is wrong.
let private hashGraph (graph: Entry[]) (tag: int64) (seed: int64) : int64 =
    if graph.Length <> EntryCount then 0L
    else
        let mutable ok = true
        let mutable hash = seed
        let mutable i = 0
        while ok && i < EntryCount do
            let entry = graph.[i]
            let index = i + 1
            ok <- entry.Index = index && entry.Word = expectedWord tag seed index
            hash <- (33L * hash + entry.Word) &&& Mask32
            i <- index
        if not ok then 0L
        elif hash = 0L then 1L
        else hash

/// Enter `phase` and spin, advancing the heartbeat, until the kernel counts another preemption.
/// The heartbeat continues from its last value, so it never goes back between phases. It never wraps either:
/// its remaining range bounds the wait. 0, or -9 when it ran out first. Only this process writes it.
let private awaitPreemption (boot: KPtr) (phase: int64) : int64 =
    kWr64 boot EvPhase phase
    let start = kRd64 boot BootPreemptions
    let mutable beat = int64 (kRd32 boot BootHeartbeat) &&& Mask32
    let mutable waiting = true
    while waiting && beat < Mask32 do
        beat <- beat + 1L
        kWr32 boot BootHeartbeat (int beat)
        waiting <- kRd64 boot BootPreemptions <= start
    if waiting then -9L else 0L

/// Collect once, recording the evidence. 0, or a negative error (see main).
let private collectMoves (boot: KPtr) (graph: Entry[]) : int64 =
    let collectionsBefore = Raw.ctxRead64 CtxCollections
    let before = int64 (kptrOfObj graph)
    kWr64 boot EvArrayBefore before
    Raw.gcCollect () |> ignore
    let after = int64 (kptrOfObj graph)
    kWr64 boot EvArrayAfter after
    let collections = Raw.ctxRead64 CtxCollections - collectionsBefore
    kWr64 boot EvCollections collections
    if collections <> 1L then -6L
    elif before = after then -7L
    else 0L

/// The kernel must have started a fresh instance, not resumed a retired heap or IPC session.
let freshLaunch (boot: KPtr) (tag: int64) (collections: int64) : bool =
    collections = 0L
    && kRd64 boot BootPreemptions = 0L && kRd32 boot BootHeartbeat = 0
    && kRd64 boot EvCtx = 0L
    && kRd64 boot EvArrayBefore = 0L && kRd64 boot EvArrayAfter = 0L
    && kRd64 boot EvCollections = 0L && kRd64 boot EvResult = 0L
    && kRd64 boot EvPhase = 0L && kRd64 boot BootRendezvous = 0L
    && kRd64 boot EvIpcResult = 0L
    && ArmUserTask.freshPage (kptrOf (dataAddress boot)) (uint64 tag)

/// Wait for the kernel's rendezvous, then enter the IPC phase. 0, or -10 for a bad rendezvous or bridge.
let startIpc (boot: KPtr) : int64 =
    let mutable rendezvous = kRd64 boot BootRendezvous
    while rendezvous = 0L do
        rendezvous <- kRd64 boot BootRendezvous
    let bridge = kRd64 boot BootBridge
    if rendezvous <> 1L || bridge = 0L || (bridge &&& 3L) <> 0L then -10L
    else
        kWr64 boot EvPhase 3L
        kWr64 boot EvIpcResult 0L
        0L

/// Run one turn of the client or service. Returns the system call to make, -11 when there is none, or -13
/// instead of exit when the graph no longer gives the hash recorded before IPC.
let ipcTurn (boot: KPtr) (graph: Entry[]) (tag: int64) (seed: int64) (turn: ArmUserTask.Turn) : int64 =
    let op = ArmUserTask.userTask (uint64 tag) (uint64 (dataAddress boot)) turn
    if op = ArmUserTask.Fatal then -11L
    elif op <> ArmUserTask.OpExit then int64 op
    else
        let hash = hashGraph graph tag seed
        if hash = 0L || hash <> kRd64 boot EvResult then -13L
        else
            kWr64 boot EvIpcResult hash
            int64 op

/// Run the client or service until it exits. `graph` stays live across every call, any of which may block.
/// Returns only a negative error (see main).
let private runIpc (boot: KPtr) (graph: Entry[]) (tag: int64) (seed: int64) (ctx: int64) (turn: ArmUserTask.Turn) : int64 =
    let page = dataAddress boot
    let mutable error = startIpc boot
    while error = 0L do
        if Raw.ctxBase () <> ctx then error <- -4L
        else
            let op = ipcTurn boot graph tag seed turn
            if op < 0L then error <- op
            else
                let returned = Raw.callRaw2 (kRd64 boot BootBridge) op page
                // Exit must not return at all.
                if returned <> 1L || op = int64 ArmUserTask.OpExit then error <- -12L
    error

let bootInfo () = kptrOf (Raw.ctxRead64 CtxBootInfo)

/// Exits through a system call, so it returns only a negative error: -1 no boot info, -2 wrong image or tag,
/// -3 invalid seed, -4 the context changed, -5 the graph did not survive the first preemption, -6 not
/// exactly one collection, -7 the collection did not move the graph, -8 the graph did not survive the
/// collection and second preemption, -9 the heartbeat ran out before a preemption was counted (EvPhase
/// tells which), -10 stale launch, bad rendezvous or bridge, -11 a task check failed, -12 the bridge
/// returned something other than 1, or returned from exit, -13 the graph did not survive IPC.
let run (boot: KPtr) (expected: uint64) (turn: ArmUserTask.Turn) : int64 =
    if kIsNull boot then -1L
    elif uint64 (kRd64 boot BootTag) <> expected
         || not (ArmUserTask.matchesPage (kptrOf (dataAddress boot)) expected) then -2L
    else
        let tag = int64 expected
        let seed = kRd64 boot BootSeed
        if seed < 1L || seed > Mask32 then -3L
        elif not (freshLaunch boot tag (Raw.ctxRead64 CtxCollections)) then -10L
        else
            let ctx = Raw.ctxBase ()
            kWr64 boot EvCtx ctx
            let graph = buildGraph tag seed
            let firstWait = awaitPreemption boot 1L
            if firstWait < 0L then firstWait
            elif Raw.ctxBase () <> ctx then -4L
            elif hashGraph graph tag seed = 0L then -5L
            else
                let error = collectMoves boot graph
                if error < 0L then error
                elif Raw.ctxBase () <> ctx then -4L
                else
                    let secondWait = awaitPreemption boot 2L
                    if secondWait < 0L then secondWait
                    else
                        // `graph` is live across both waits and the collection.
                        let hash = hashGraph graph tag seed
                        if Raw.ctxBase () <> ctx then -4L
                        elif hash = 0L then -8L
                        else
                            kWr64 boot EvResult hash
                            runIpc boot graph tag seed ctx turn
