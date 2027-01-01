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

let private rtManagedCleaners = 64L
let private rtManagedRoots = 16L

/// Pages of a managed window's address space.
let private rtManagedPages (semispace: int) (literalSize: int) : int =
    let bytes =
        4096L + 8L + int64 literalSize + 2L * int64 semispace
        + rtManagedCleaners * 24L + rtManagedRoots * 8L + 16L
    int ((bytes + 4095L) / 4096L)

let rtManagedOpenSized semispace code literalBase literalSize (initializers: int[]) =
    let pages = rtManagedPages semispace literalSize
    // Cap guaranteed pages to the actual window size so tiny 16-64 KiB actors
    // do not reserve a 1 MiB commit floor.
    let guaranteed = min (pages * 1<pages>) (bytesToPagesCeil ((1048576L + int64 literalSize) * 1L<bytes>))
    let window = rtHeapWindowAlloc (pages * 1<pages>) guaranteed
    if kIsNull window then None
    else
        let size = int64 pages * 4096L - 16L
        let record = int64 window + size
        let ctx = Raw.heapWindowInit (int64 window) size (code + int64 literalBase) (int64 literalSize) rtManagedCleaners rtManagedRoots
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

// osimg has already relocated static actors' private code, runtime and function
// tables; dynamically loaded Pure-PIC v4 driver actors are served by the
// non-special driver-loader process via an explicit off-heap broker page
// registered at boot slot 0x148L.
let rtDynBrokerBootOff = 0x148L
let rtDynBrokerOpOpen = 1L
let rtDynBrokerOpClose = 2L
let rtDynBrokerStateIdle = 0L
let rtDynBrokerStatePending = 1L
let rtDynBrokerStateReply = 2L
let rtDynBrokerStateOffline = 3L

type private ActorBacking =
    | StaticActor of ManagedWindow
    | DynamicActor of instanceId: int * recordSlot: int64 * contextSlot: int64

type ActorInstance = private { Backing: ActorBacking; Entry: int64 }

let private rtActorSemispace = 524288

// Address of the actor's record { id; init; entry; literals }, or 0.
let private rtActorFind (id: int) : int64 =
    let directory = rtBootRd 0xA0L
    if directory = 0L then 0L
    else
        let mutable remaining = Raw.rd64 directory
        let mutable p = directory + 8L
        while remaining > 0L && Raw.rd64 p <> int64 id do
            p <- p + 32L
            remaining <- remaining - 1L
        if remaining = 0L then 0L else p

// The word before the literals holds their size.
let private rtActorLiteralSize (literals: int64) : int = int (Raw.rd64 (literals - 8L))

let private rtDynBrokerCall (op: int64) (arg: int64) : struct (bool * int * int64 * int64 * int64) =
    let b = rtBootRd rtDynBrokerBootOff
    if b = 0L || int (selfPid ()) = 0 then struct (false, 0, 0L, 0L, 0L)
    else
        let bk = kptrOf b
        // Sleep at 0% CPU until driver-loader publishes ready (1) or offline (2).
        let readyDeadline = deadlineInMs 15000L<ms>
        while kRd64 bk 88<bytes> = 0L && not (deadlinePassed readyDeadline) do
            syncUntil Never (deadlineInMs 2L<ms>) |> ignore
        if kRd64 bk 88<bytes> <> 1L then
            struct (false, 0, 0L, 0L, 0L)
        else
            // Sleepable acquire on +0 (never hold spinDepth across syncUntil).
            while kXchg64 bk 0<bytes> 1L <> 0L do
                syncUntil Never (deadlineInMs 1L<ms>) |> ignore
            let st0 = kRd64 bk 8<bytes>
            if st0 = rtDynBrokerStateOffline then
                kWr64 bk 0<bytes> 0L
                struct (false, 0, 0L, 0L, 0L)
            else
                kWr64 bk 16<bytes> op
                kWr64 bk 24<bytes> arg
                kWr64 bk 80<bytes> (int64 (selfPid ()))
                dmaWmb ()
                kWr64 bk 8<bytes> rtDynBrokerStatePending
                let deadline = deadlineInMs 15000L<ms>
                while kRd64 bk 8<bytes> = rtDynBrokerStatePending && not (deadlinePassed deadline) do
                    syncUntil Never (deadlineInMs 1L<ms>) |> ignore
                let st = kRd64 bk 8<bytes>
                let result =
                    if st = rtDynBrokerStateReply then
                        let ok = kRd64 bk 32<bytes> = 1L
                        let instId = int (kRd64 bk 40<bytes>)
                        let entry = kRd64 bk 48<bytes>
                        let record = kRd64 bk 56<bytes>
                        let ctx = kRd64 bk 64<bytes>
                        kWr64 bk 8<bytes> rtDynBrokerStateIdle
                        struct (ok, instId, entry, record, ctx)
                    else
                        if st = rtDynBrokerStatePending then kWr64 bk 8<bytes> rtDynBrokerStateIdle
                        struct (false, 0, 0L, 0L, 0L)
                kWr64 bk 0<bytes> 0L
                result

/// The most pages that one open instance of an actor with a custom semispace
/// can hold, page tables included. 0 if the image has no such actor.
let rtActorPageCostSized (id: int) (semispace: int) : int =
    let p = rtActorFind id
    if p = 0L || semispace < 4096 then 0
    else
        let size = rtActorLiteralSize (Raw.rd64 (p + 24L))
        pageHeapWindowCost (rtManagedPages semispace size * 1<pages>)

/// The most pages that one open instance of an actor can hold, page tables
/// included. 0 if the image has no such actor: then it cannot be opened either.
let rtActorPageCost (id: int) : int = rtActorPageCostSized id rtActorSemispace

/// Open a separately compiled actor with an explicit semispace size (e.g.
/// 16-64 KiB for small protocol/HID actors instead of the 512 KiB default).
let rtActorOpenSized (id: int) (semispace: int) =
    if semispace < 4096 then None
    else
        let p = rtActorFind id
        if p <> 0L then
            let init = Raw.rd64 (p + 8L)
            let entry = Raw.rd64 (p + 16L)
            let literals = Raw.rd64 (p + 24L)
            // Both symbols belong to the same PE image. Offsets, not absolute
            // addresses, fit the initializer ABI even when UEFI rebases it.
            match rtManagedOpenSized semispace init (int (literals - init)) (rtActorLiteralSize literals) [| 0 |] with
            | Some heap when rtManagedRoot heap 0 <> 0L ->
                Some { Backing = StaticActor heap; Entry = entry }
            | Some heap ->
                rtManagedClose heap
                None
            | None -> None
        else
            let struct (ok, instId, entry, record, ctx) = rtDynBrokerCall rtDynBrokerOpOpen (int64 id)
            if ok && entry <> 0L && record <> 0L && ctx <> 0L then
                Some { Backing = DynamicActor (instId, record, ctx); Entry = entry }
            else None

let rtActorOpen (id: int) = rtActorOpenSized id rtActorSemispace

let rtActorCall (instance: ActorInstance) (word: int64) =
    match instance.Backing with
    | StaticActor w -> rtManagedCall w instance.Entry word
    | DynamicActor (_, record, ctx) ->
        let result = Raw.callRaw3 instance.Entry record word 0L
        if Raw.rd64 (ctx - 168L) <> 0L then None else Some result

let rtActorClose (instance: ActorInstance) =
    match instance.Backing with
    | StaticActor w -> rtManagedClose w
    | DynamicActor (instId, _, _) ->
        rtDynBrokerCall rtDynBrokerOpClose (int64 instId) |> ignore

// A permanently bound device can have callers on different moving heaps.
// Its lock must cover invocation. Publish only stable entry, record and
// context addresses, never the managed ActorInstance or a closure pointer.
let rtActorToken (instance: ActorInstance) =
    match instance.Backing with
    | StaticActor w -> struct (instance.Entry, w.Record, w.Context)
    | DynamicActor (_, record, ctx) -> struct (instance.Entry, record, ctx)

let rtActorInvoke entry record context input =
    if Raw.rd64 (context - 168L) <> 0L then 0L
    else
        let result = Raw.callRaw3 entry record input 0L
        if Raw.rd64 (context - 168L) <> 0L then 0L else result

// Dynamic .rbo heap helpers (keep all Raw.* access strictly inside rt_heap.fs).
type DynHeapWindow =
    private { DBase: KPtr; DRecord: int64; DContext: int64; DRoots: int64; DHeapBase: int64; DPermStart: int64; DPermCap: int64 }

let rtDynWindowClose (w: DynHeapWindow) =
    rtHeapWindowFree w.DBase

let rtDynWindowOpen (semispace: int) (permReserve: int) (cleaners: int) (roots: int) : DynHeapWindow option =
    let permAligned = (permReserve + 7) &&& ~~~7
    let bytes = 4096L + 8L + int64 permAligned + 2L * int64 semispace + int64 cleaners * 24L + int64 roots * 8L + 16L
    let pages = int ((bytes + 4095L) / 4096L)
    let guaranteed = bytesToPagesCeil ((1048576L + int64 permAligned) * 1L<bytes>)
    let win = rtHeapWindowAlloc (pages * 1<pages>) guaranteed
    if kIsNull win then None
    else
        let total = int64 pages * 4096L - 16L
        let record = int64 win + total
        let permStart = int64 win + 4096L + 8L
        // Pass permSrc = permStart so rt_heap_window_init copies zeroed pages onto themselves.
        let ctx = Raw.heapWindowInit (int64 win) total permStart (int64 permAligned) (int64 cleaners) (int64 roots)
        Raw.wr64 record ctx
        Raw.wr64 (record + 8L) 0L
        let rootsBase = Raw.rd64 (ctx - 80L)
        let hb = int64 win + 4096L
        Some { DBase = win; DRecord = record; DContext = ctx; DRoots = rootsBase; DHeapBase = hb; DPermStart = permStart; DPermCap = int64 permAligned }

let rtDynWindowContext (w: DynHeapWindow) = w.DContext
let rtDynWindowRecord (w: DynHeapWindow) = w.DRecord
let rtDynWindowRoots (w: DynHeapWindow) = w.DRoots
let rtDynWindowHeapBase (w: DynHeapWindow) = w.DHeapBase
let rtDynWindowPermStart (w: DynHeapWindow) = w.DPermStart
let rtDynWindowPermCap (w: DynHeapWindow) = w.DPermCap
let rtDynWindowRoot (w: DynHeapWindow) (slot: int) = Raw.rd64 (w.DRoots + int64 slot * 8L)
let rtDynWindowSetRoot (w: DynHeapWindow) (slot: int) (v: int64) = Raw.wr64 (w.DRoots + int64 slot * 8L) v
let rtDynWindowGcCount (w: DynHeapWindow) = Raw.rd64 (w.DContext + int64 rtHostGcCount)
let rtDynWindowThrew (w: DynHeapWindow) = Raw.rd64 (w.DContext - 168L) <> 0L
let rtDynWindowGcCollect (w: DynHeapWindow) =
    Raw.wr64 (w.DContext - 168L) 0L
    // Call gc_collect via Raw.callRaw1 if supplied by caller.
    ()

let rtDynCallMain (w: DynHeapWindow) (entryAddr: int64) : bool =
    Raw.wr64 (w.DContext - 168L) 0L
    Raw.callRaw1 entryAddr w.DContext |> ignore
    Raw.wr64 (w.DContext + 168L) 0L // reset outer EntryRBP after <main>
    Raw.rd64 (w.DContext - 168L) = 0L

let rtDynCallClosure (w: DynHeapWindow) (closureEntryAddr: int64) (rootSlot: int) (arg1: int64) (arg2: int64) : int64 option =
    Raw.wr64 w.DRecord w.DContext
    Raw.wr64 (w.DRecord + 8L) (int64 rootSlot)
    let res = Raw.callRaw3 closureEntryAddr w.DRecord arg1 arg2
    if Raw.rd64 (w.DContext - 168L) <> 0L then None else Some res

let rtDynCallRaw1 (addr: int64) (arg0: int64) : int64 = Raw.callRaw1 addr arg0
let rtDynCallRaw3 (addr: int64) (arg0: int64) (arg1: int64) (arg2: int64) : int64 = Raw.callRaw3 addr arg0 arg1 arg2
[<NoAlloc>]
let rtDynRd8 (addr: int64) : int = Raw.rd8 addr
[<NoAlloc>]
let rtDynRd16 (addr: int64) : int = Raw.rd16 addr
[<NoAlloc>]
let rtDynRd32 (addr: int64) : int = Raw.rd32 addr
[<NoAlloc>]
let rtDynRd64 (addr: int64) : int64 = Raw.rd64 addr
[<NoAlloc>]
let rtDynWr8 (addr: int64) (v: int) = Raw.wr8 addr v
[<NoAlloc>]
let rtDynWr16 (addr: int64) (v: int) = Raw.wr16 addr v
[<NoAlloc>]
let rtDynWr32 (addr: int64) (v: int) = Raw.wr32 addr v
[<NoAlloc>]
let rtDynWr64 (addr: int64) (v: int64) = Raw.wr64 addr v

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
    let t0 = ArchHw.rdCounter ()
    gcCollect ()
    let ticks = ArchHw.rdCounter () - t0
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
