// S2 bring-up on the booted kernel: two native procs with their own heaps (A = the kernel's boot
// heap, B = a window laid out by rt_heap_window_init), switching with process_switch, both
// allocating until they collect, cleaners firing in both, plus RC.md 9.3 (b) a scalar global
// written by B and read by A, and (c) a raw-view table written by A and read by B.
[<AutoOpen>]
module S2Main

type PerProcAttribute() =
    inherit System.Attribute()
type HeapEntryAttribute() =
    inherit System.Attribute()

// Native-host runtime builtins not (yet) in the OS prelude.
[<CompilerIntrinsic("rt_copy_graph")>]
let rtCopyGraph (f: unit -> unit) (dstCtx: int64) (moduleRec: int64) (slotSet: int64) : int64 = 0L
[<CompilerIntrinsic("heap_entry_slots")>]
let heapEntrySlots (f: unit -> unit) : int64 = 0L
[<CompilerIntrinsic("obj_addr")>]
let arrayAddr (a: int64[]) : int64 = 0L
[<CompilerIntrinsic("obj_addr")>]
let closure1Addr (f: int64 -> int64) : int64 = 0L
[<CompilerIntrinsic("rt_heap_window_init")>]
let rtHeapWindowInit (start: int64) (total: int64) (permSrc: int64) (permBytes: int64) (cleanerCap: int64) (rootCount: int64) : int64 = 0L
[<CompilerIntrinsic("gc_collect")>]
let gcCollect () : int64 = 0L
[<CompilerIntrinsic("proc_entry_addr")>]
let procEntryAddr () : int64 = 0L
[<CompilerIntrinsic("cleaner_add")>]
let cleanerAddL (o: int64 list) (cookie: int64) : int64 = 0L

// Native host block fields (NativeHostLayout.NativeHost), relative to a context.
let hostGcCount = -24
let hostLiveBytes = -32
let hostCleanerCount = -48
let hostFiredBase = -64
let hostFiredCount = -72
let hostBootInfo = -120
let ctxToHeapBase = 1568L
let ctxModuleRoot = 1480

// ---- a bump page allocator over the UEFI memory map -------------------------
let mutable freeNext = 0L
let mutable freeEnd = 0L

let memInit () =
    let bi = kptrOf (ctxRead64 hostBootInfo)
    let map = kRdPtr bi 0x50
    let count = int (kRd64 bi 0x58)
    let dsz = int (kRd64 bi 0x60)
    let mutable best = 0L
    let mutable bestPages = 0L
    for i in 0 .. count - 1 do
        let d = kAdd map (i * dsz)
        let start = kRd64 d 8
        let pages = kRd64 d 24
        if kRd32 d 0 = 7 && start >= 0x100000L && pages > bestPages then
            best <- start
            bestPages <- pages
    freeNext <- best
    freeEnd <- best + bestPages * 4096L

let pagesAlloc (n: int) : KPtr =
    let bytes = int64 n * 4096L
    if freeNext <> 0L && freeNext + bytes <= freeEnd then
        let p = kptrOf freeNext
        freeNext <- freeNext + bytes
        kZero p (n * 4096)
        p
    else kptrNull

// ---- shared state ------------------------------------------------------------
// (b) a module-level scalar: static .data under StaticScalarGlobals, one copy for every heap.
let mutable sharedRounds = 0L

// (c) a raw-view table entry, written by A and read by B.
[<Struct; RawOverlay>]
type Slot = { mutable Seq: int64; mutable Val: int64 }

// (a)/(d) a per-proc closure global; (f) a big module array no spawned proc needs.
[<PerProc>]
let mutable mine : int64 -> int64 = fun v -> v
let big : int64[] = Array.zeroCreate 4000

/// Slot index of the module-record field holding `ref` (a heap offset), or -1.
let findSlot (recAddr: int64) (fields: int64) (ref: int64) =
    let mutable found = -1L
    let mutable i = 0L
    while i < fields do
        if (kRd64 (kptrOf recAddr) (int (8L + i * 4L)) &&& 0xFFFFFFFFL) = ref then found <- i
        i <- i + 1L
    found

// ---- the workload -------------------------------------------------------------
/// The spawn copy: `f` is a heap-entry root, so the front end hands this function its slot set.
let copyInto (ctxB: int64) ([<HeapEntry>] f: unit -> unit) : int64 * int64 =
    let set = heapEntrySlots f
    rtCopyGraph f ctxB 0L set, set

let rec build (n: int64) (acc: int64 list) = if n = 0L then acc else build (n - 1L) (n :: acc)
let rec sum (l: int64 list) (acc: int64) = match l with [] -> acc | h :: t -> sum t (acc + h)

let mutable passes = 0
let mutable fails = 0
let check (name: string) (ok: bool) =
    if ok then
        passes <- passes + 1
        putS "[S2] PASS "
    else
        fails <- fails + 1
        putS "[S2] FAIL "
    putS name
    nl ()

let rounds = 12L

/// Proc B's body: a top-level function, so the heap-entry analysis follows it (a local closure
/// passed as the root is not followed yet).
let s2Worker (outp: KPtr) (table: KPtr) (areaA: KPtr) (areaB: KPtr) (ctxA: int64) () =
    let mutable round = 0L
    while true do
        let l = build (4000L + round) []
        kWr64 outp (384 + int round * 8) (cleanerAddL [ round; 2L ] (1000L + round))
        kWr64 outp (int round * 8) (sum l 0L)
        let s = kStruct<Slot> table
        kWr64 outp (128 + int round * 8) (s.Val - s.Seq)
        sharedRounds <- sharedRounds + 1L
        mine <- (fun v -> v * 3L + round)
        if round = rounds - 1L then
            kWr64 outp 1024 (ctxRead64 hostCleanerCount)
            kWr64 outp 1032 (ctxRead64 hostFiredCount)
        gcCollect () |> ignore
        if round = rounds - 1L then
            kWr64 outp 1040 (ctxRead64 hostCleanerCount)
            kWr64 outp 1048 (ctxRead64 hostFiredCount)
        kWr64 outp (256 + int round * 8) (mine 5L)
        processSwitch (kRaw areaB) (kRaw areaA) ctxA
        round <- round + 1L

let main () : int64 =
    uartInit ()
    putS "[S2] rbt kernel up\n"
    memInit ()
    putS "[S2] free memory: "
    putx freeNext
    putS " .. "
    putx freeEnd
    nl ()
    let guardB = pagesAlloc 1             // canary page between B's window and B's stack
    let stackB = pagesAlloc 256           // 1 MiB stack for B (it grows down towards guardB)
    let windowB = pagesAlloc 256          // 1 MiB heap window for B
    let areas = pagesAlloc 1              // process_switch save areas (A at +0, B at +32)
    let table = pagesAlloc 1              // (c) the raw table
    let outp = pagesAlloc 1               // B's results: [r*8] list sums, [128 + r*8] table reads
    check "page allocation from the UEFI memory map" (windowB <> kptrNull && outp <> kptrNull)
    for i in 0 .. 511 do kWr64 guardB (i * 8) 0x5A5A5A5A5A5A5A5AL
    let ctxA = ctxSelfAddr ()
    let ctxB = rtHeapWindowInit (kRaw windowB) (256L * 4096L) 0L 0L 64L 16L
    check "heap B laid out by rt_heap_window_init" (ctxB <> 0L)
    let areaA = kAdd areas 0
    let areaB = kAdd areas 32
    // The slot set: only `mine`'s slot of the module record (RB6's front end will emit it).
    big.[0] <- 1L
    let hbA = ctxA + ctxToHeapBase
    let modRef = ctxRead64 ctxModuleRoot &&& 0xFFFFFFFFL
    let recAddr = hbA + modRef
    let fields = ((kRd64 (kptrOf recAddr) 0 &&& 0xFFFFFFFFL) >>> 16) - 1L
    let mineSlot = findSlot recAddr fields (closure1Addr mine - hbA)
    let bigSlot = findSlot recAddr fields (arrayAddr big - hbA)
    putS "[S2] module record: fields="
    putd (int fields)
    putS " mine slot="
    putd (int mineSlot)
    putS " big slot="
    putd (int bigSlot)
    nl ()
    check "module record published (ctx EmbedderModuleRoot), slots of mine and big found" (modRef <> 0L && mineSlot >= 0L && bigSlot >= 0L)
    let wref, setAddr = copyInto ctxB (s2Worker outp table areaA areaB ctxA)
    let set = kptrOf setAddr
    putS "[S2] slot set @"
    putx setAddr
    if setAddr <> 0L then
        putS " words="
        putd (int (kRd64 set 0))
        putS " w0="
        putx (kRd64 set 8)
    nl ()
    let inSet (slot: int64) = setAddr <> 0L && slot >= 0L && ((kRd64 set (8 + int (slot / 64L) * 8) >>> int (slot % 64L)) &&& 1L) = 1L
    check "worker's slot set (heap_entry_slots) has mine, not big" (inSet mineSlot && not (inSet bigSlot))
    check "worker closure copied into heap B (rt_copy_graph, slot set)" (wref <> 0L)
    let hb0 = kptrOf ctxB
    let bytesB = kRd64 hb0 0 - kRd64 hb0 64
    putS "[S2] B bytes after spawn: "
    putd (int bytesB)
    nl ()
    check "9.3(f): spawned heap holds only its slot set (B < 8000 bytes, big not copied)" (bytesB > 0L && bytesB < 8000L)
    mine <- (fun v -> v + 1000L)
    let top = kAdd stackB (256 * 4096 - 64)
    kWr64 top 0 (procEntryAddr ())
    kWr64 top 8 0L
    kWr64 areaB 0 (kRaw top)
    kWr64 areaB 8 0L
    kWr64 areaB 16 (ctxB + ctxToHeapBase + wref)
    let mutable total = 0L
    let mutable mineA = true
    let mutable r = 0L
    while r < rounds do
        let mutable s = kStruct<Slot> table
        s.Seq <- r
        s.Val <- r * 7L + 1L
        let l = build 4000L []
        cleanerAddL [ r; 3L ] (2000L + r) |> ignore
        total <- total + sum l 0L
        processSwitch (kRaw areaA) (kRaw areaB) ctxB
        if mine 5L <> 1005L then mineA <- false
        r <- r + 1L
    let live = gcCollect ()
    // A: the kernel heap
    check "A: list sums across switches" (total = rounds * 8002000L)
    check "A: gc_collect ran on the kernel heap" (ctxRead64 hostGcCount > 0L && live >= 0L)
    let firedA = ctxRead64 hostFiredCount
    let firedBaseA = kptrOf (ctxRead64 hostFiredBase)
    let mutable firedAok = firedA > 0L
    for i in 0 .. int firedA - 1 do
        let c = kRd64 firedBaseA (i * 8)
        if c < 2000L || c >= 2000L + rounds then firedAok <- false
    check "A: cleaners fired for dead objects (cookies 2000..)" firedAok
    // B: its own heap
    let hb = kptrOf ctxB
    let mutable sumsOk = true
    let mutable tableOk = true
    let mutable mineB = true
    for i in 0 .. int rounds - 1 do
        let n = 4000L + int64 i
        if kRd64 outp (i * 8) <> n * (n + 1L) / 2L then sumsOk <- false
        if kRd64 outp (128 + i * 8) <> int64 i * 6L + 1L then tableOk <- false
        if kRd64 outp (256 + i * 8) <> 15L + int64 i then mineB <- false
    check "B: list sums computed on heap B" sumsOk
    check "B: collections on heap B" (kRd64 hb hostGcCount > 1L)
    let firedB = kRd64 hb hostFiredCount
    let firedBaseB = kptrOf (kRd64 hb hostFiredBase)
    let mutable firedBok = firedB > 0L
    for i in 0 .. int firedB - 1 do
        let c = kRd64 firedBaseB (i * 8)
        if c < 1000L || c >= 1000L + rounds then firedBok <- false
    check "B: cleaners fired for dead objects (cookies 1000..)" firedBok
    let mutable guardOk = true
    for i in 0 .. 511 do
        if kRd64 guardB (i * 8) <> 0x5A5A5A5A5A5A5A5AL then guardOk <- false
    let mutable low = 0
    while low < 256 * 4096 && kRd64 stackB low = 0L do low <- low + 8
    putS "[S2] B stack used: "
    putd (256 * 4096 - low)
    putS " bytes of 1 MiB"
    nl ()
    check "B's stack stayed within its 1 MiB (guard page intact)" guardOk
    check "9.3(b): scalar global written by B, read by A" (sharedRounds = rounds)
    check "9.3(c): raw-view table written by A, read by B" tableOk
    check "9.3(a): B's closure in its per-proc global survives B's collections" mineB
    check "9.3(d): per-proc globals independent (A's mine unchanged by B)" (mineA && mine 5L = 1005L && big.[0] = 1L)
    putS "[S2] A: cleaners="
    putd (int (ctxRead64 hostCleanerCount))
    putS " gc="
    putd (int (ctxRead64 hostGcCount))
    putS " fired="
    putd (int firedA)
    putS " B: gc="
    putd (int (kRd64 hb hostGcCount))
    putS " fired="
    putd (int firedB)
    putS " cleaners="
    putd (int (kRd64 hb hostCleanerCount))
    putS " live="
    putd (int (kRd64 hb hostLiveBytes))
    nl ()
    putS "[S2] B in-proc: add results"
    for i in 0 .. int rounds - 1 do
        putS " "
        putd (int (kRd64 outp (384 + i * 8)))
    putS "; before last gc cleaners="
    putd (int (kRd64 outp 1024))
    putS " fired="
    putd (int (kRd64 outp 1032))
    putS "; after cleaners="
    putd (int (kRd64 outp 1040))
    putS " fired="
    putd (int (kRd64 outp 1048))
    nl ()
    putS "[S2] B ctx="
    putx ctxB
    putS " from="
    putx (kRd64 hb 64)
    putS " to="
    putx (kRd64 hb 72)
    putS " size="
    putx (kRd64 hb 80)
    putS " perm="
    putx (kRd64 hb -96)
    putS ".."
    putx (kRd64 hb -104)
    nl ()
    putS "[S2] B tables: cleaners@"
    putx (kRd64 hb -40)
    putS " fired@"
    putx (kRd64 hb -64)
    putS " roots@"
    putx (kRd64 hb -80)
    putS " cap="
    putd (int (kRd64 hb -56))
    nl ()
    let ctab = kptrOf (kRd64 hb -40)
    putS "[S2] B cleaner refs:"
    for i in 0 .. 3 do
        putS " "
        putx (kRd64 ctab (i * 16))
        putS "/"
        putd (int (kRd64 ctab (i * 16 + 8)))
    nl ()
    let atab = kptrOf (ctxRead64 -40)
    putS "[S2] A ctx="
    putx ctxA
    putS " from="
    putx (ctxRead64 64)
    putS " size="
    putx (ctxRead64 80)
    putS " ref0="
    putx (kRd64 atab 0)
    nl ()
    putS "[S2] done pass="
    putd passes
    putS " fail="
    putd fails
    nl ()
    cpuCli ()
    while true do cpuHlt ()
    0L
