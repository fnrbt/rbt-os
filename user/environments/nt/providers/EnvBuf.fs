/// Canonical off-heap & shared-memory refcounted buffer + GC cleaner primitive
/// for RBT-OS user environments (rbt_nt.dll and rbt_posix.so), mirroring os/ipc.fs's BufRef.
///
/// Design philosophy (matching RBT-OS kernel IPC):
/// - Cleaner-driven lifetime is the primary, zero-boilerplate ownership model.
///   Internal F# code passes `BufRef` as a plain value with ZERO manual try/finally
///   or multi-bail-point free paths on error returns.
/// - Deleting a Win32/COM handle from a handle table simply drops the table's `BufRef`
///   reference; the uniform GC cleaner path decrements the refcount and reclaims the
///   off-heap or Shm/1 backing when refcount hits 0.
/// - Optional deterministic `release` is provided strictly as an idempotent boundary
///   optimization; double-release and subsequent GC cleaner firing are guaranteed no-ops
///   via generational per-owner tickets (zero double-free, zero ABA hazard).
///
/// Cleaner backends:
/// 1. NativeHost Cleaner Table (when `bindHeapWindow` is bound under `--external-heap`):
///    Uses `cleaner_add`, `NativeHost.FiredBase`/`FiredCount`, and automatic `cleanerTableGrow`
///    beyond default `CleanerCap` (256 entries in rbtc --shared).
/// 2. Native WeakKeyRecord fallback (default internal-heap `--shared` where `ctx_read64` is
///    forbidden by rbtc): uses `rt_gc_collect`'s built-in `WeakKeyRecord` clearing
///    (`fsharp_weak_record_new`) with O(1) fast-path check via `fsharp_gc_count`.
/// 3. Host .NET / FSI (`!RBT_NT && !RBT_POSIX`): uses `Marshal.AllocHGlobal`/`FreeHGlobal`
///    and `System.WeakReference<BufRef>`.
module EnvironmentBuffers

#if RBT_NT || RBT_POSIX

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let private ptrRead8 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read16")>]
let private ptrRead16 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read32")>]
let private ptrRead32 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read64")>]
let private ptrRead64 (addr: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write8")>]
let private ptrWrite8 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write16")>]
let private ptrWrite16 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write32")>]
let private ptrWrite32 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write64")>]
let private ptrWrite64 (addr: int64) (value: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("gc_collect")>]
let private rtGcCollect () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("fsharp_gc_count")>]
let private rtGcCount (dummy: int64) : int64 = failwith "intrinsic"

#if RBT_NT

[<CompilerIntrinsic("win64:VirtualAlloc")>]
let private winVirtualAlloc (lpAddress: int64) (dwSize: int64) (flAllocationType: int64) (flProtect: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:VirtualFree")>]
let private winVirtualFree (lpAddress: int64) (dwSize: int64) (dwFreeType: int64) : int64 =
    failwith "intrinsic"

#else

[<CompilerIntrinsic("call_raw2")>]
let private callRaw2 (fn: int64) (a: int64) (b: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw3")>]
let private callRaw3 (fn: int64) (a: int64) (b: int64) (c: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("nativeCell:envBufPagesAlloc")>]
let private posixPagesAllocCell () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("nativeCell:envBufPagesFree")>]
let private posixPagesFreeCell () : int64 = failwith "intrinsic"

#endif

#else

open System
open System.Runtime.InteropServices

let private ptrRead8 (addr: int64) : int = int (Marshal.ReadByte(nativeint addr))
let private ptrRead16 (addr: int64) : int = int (uint16 (Marshal.ReadInt16(nativeint addr)))
let private ptrRead32 (addr: int64) : int = Marshal.ReadInt32(nativeint addr)
let private ptrRead64 (addr: int64) : int64 = Marshal.ReadInt64(nativeint addr)
let private ptrWrite8 (addr: int64) (value: int) : unit = Marshal.WriteByte(nativeint addr, byte value)
let private ptrWrite16 (addr: int64) (value: int) : unit = Marshal.WriteInt16(nativeint addr, int16 value)
let private ptrWrite32 (addr: int64) (value: int) : unit = Marshal.WriteInt32(nativeint addr, value)
let private ptrWrite64 (addr: int64) (value: int64) : unit = Marshal.WriteInt64(nativeint addr, value)

#endif

// ---- Constants (NativeHostLayout + RuntimeContextLayout) --------------------

[<Literal>]
let private MaxSignedAddr = 0x7FFFFFFFFFFFFFFFL

[<Literal>]
let private HeaderBytes = 4096L

[<Literal>]
let private ContextSize = 1584L

[<Literal>]
let private NativeHostMagic = 0x3130424854425252L // "RBTNHB01"

[<Literal>]
let private HostOffMagic = -8L

[<Literal>]
let private HostOffGcCount = -24L

[<Literal>]
let private HostOffLiveBytes = -32L

[<Literal>]
let private HostOffCleanerBase = -40L

[<Literal>]
let private HostOffCleanerCount = -48L

[<Literal>]
let private HostOffCleanerCap = -56L

[<Literal>]
let private HostOffFiredBase = -64L

[<Literal>]
let private HostOffFiredCount = -72L

[<Literal>]
let private MaxCleanerCap = 1048576L

[<Literal>]
let private WinMemCommitReserve = 0x3000L

[<Literal>]
let private WinPageReadWrite = 0x04L

[<Literal>]
let private WinMemRelease = 0x8000L

[<Literal>]
let private PageBytes = 4096L

[<Literal>]
let private PosixProtReadWrite = 2L

// ---- Public Types -----------------------------------------------------------

type BufKind =
    | RawAlloc = 1
    | ShmMapped = 2

/// Tiny GC-managed handle owning exactly +1 reference to an off-heap or shared-memory buffer.
/// Pass freely by value; no manual release paths are required on error bail-outs.
[<NoEquality; NoComparison>]
type BufRef =
    private {
        SlotId: int
        SlotGen: int
        TicketId: int
        TicketGen: int
        mutable Released: bool
    }

[<NoEquality; NoComparison>]
type BufStats = {
    LiveBuffers: int
    LiveBytes: int64
    PeakBytes: int64
    TotalAllocs: int64
    TotalFrees: int64
    ExplicitReleases: int64
    CleanerFires: int64
    CleanerTableCap: int64
    CleanerTableCount: int64
    CleanerFiredPending: int64
    CleanerTableGrows: int64
    UsingNativeCleanerTable: bool
}

#if RBT_NT || RBT_POSIX

[<CompilerIntrinsic("cleaner_add")>]
let private rtCleanerAdd (owner: BufRef) (cookie: int64) : int64 = failwith "intrinsic"

/// GC-native WeakKeyRecord (NativeHostRuntime.fs):
///   slot 0: weak Key reference (non-zero 32-bit heap offset while live; cleared to 0 by rt_gc_collect on death)
///   slot 1: raw TicketId
///   slot 2: raw TicketGen
///   slot 3: collector link (must be 0; cleared by collector)
[<NoEquality; NoComparison>]
type private WeakCell = {
    KeyBits: int
    TicketId: int
    TicketGen: int
    Link: int
}

[<CompilerIntrinsic("fsharp_weak_record_new:EnvBufWeakCell:gc=0")>]
let private weakCellNew (key: BufRef) (ticketId: int) (ticketGen: int) (link: int) : WeakCell =
    failwith "intrinsic"

#endif

// ---- Internal Descriptor & Ticket Tables ------------------------------------

[<NoEquality; NoComparison>]
type private BufSlot = {
    mutable Active: bool
    mutable Gen: int
    mutable Kind: BufKind
    mutable Addr: int64
    mutable Length: int64
    mutable AllocBytes: int64
    mutable RefCount: int
    mutable ReleaseCookie: int64
    mutable ReleaseFn: (int64 -> unit) option
    mutable NextFree: int
}

[<NoEquality; NoComparison>]
type private OwnerTicket = {
    mutable Active: bool
    mutable Gen: int
    mutable SlotId: int
    mutable SlotGen: int
    mutable NextFree: int
}

#if !RBT_NT && !RBT_POSIX
[<NoEquality; NoComparison>]
type private HostWeakEntry = {
    Ref: System.WeakReference<BufRef>
    TicketId: int
    TicketGen: int
}
#endif

let private makeEmptySlot () : BufSlot =
    { Active = false
      Gen = 1
      Kind = BufKind.RawAlloc
      Addr = 0L
      Length = 0L
      AllocBytes = 0L
      RefCount = 0
      ReleaseCookie = 0L
      ReleaseFn = None
      NextFree = -1 }

let private makeEmptyTicket () : OwnerTicket =
    { Active = false
      Gen = 1
      SlotId = -1
      SlotGen = 0
      NextFree = -1 }

// NOTE: All module-level state is initialized without lambdas or foreign calls so
// rbtc --shared's `rejectForeignInitialization` check never sees indirect calls in <main>.
let mutable private slots : BufSlot[] = [||]
let mutable private slotCount = 0
let mutable private slotFreeHead = -1

let mutable private tickets : OwnerTicket[] = [||]
let mutable private ticketCount = 0
let mutable private ticketFreeHead = -1

// Optional custom raw backing allocator override (None = default OS allocator).
let mutable private customRawAlloc : (int64 -> int64) option = None
let mutable private customRawFree : (int64 -> int64 -> unit) option = None

// Bound NativeHost RuntimeContext address (0L = internal-heap WeakCell fallback).
let mutable private boundCtx = 0L
let mutable private grownCleanerMem = 0L
let mutable private grownCleanerBytes = 0L
let mutable private tableGrowCount = 0L

#if RBT_NT || RBT_POSIX
let mutable private weakCells : WeakCell[] = [||]
let mutable private weakCellCount = 0
let mutable private lastObservedGcCount = 0L
#else
let mutable private hostWeaks : HostWeakEntry[] = [||]
let mutable private hostWeakCount = 0
#endif

// Statistics & off-heap GC pressure threshold (0 = drain-only, >0 = collect when reached).
let mutable private liveBuffers = 0
let mutable private liveBytes = 0L
let mutable private peakBytes = 0L
let mutable private totalAllocs = 0L
let mutable private totalFrees = 0L
let mutable private explicitReleases = 0L
let mutable private cleanerFires = 0L
let mutable private pressureThreshold = 0L

// ---- Low-level Range & Backing Allocation Helpers ---------------------------

let private validRange (address: int64) (length: int64) : bool =
    address > 0L && length > 0L && address <= MaxSignedAddr - length

let private boundsOk (bufLen: int64) (offset: int64) (accessSize: int64) : bool =
    offset >= 0L && accessSize > 0L && offset <= bufLen - accessSize

let private zeroRawMemory (addr: int64) (bytes: int64) : unit =
    let mutable i = 0L
    while i + 8L <= bytes do
        ptrWrite64 (addr + i) 0L
        i <- i + 8L
    while i < bytes do
        ptrWrite8 (addr + i) 0
        i <- i + 1L

let private copyRawMemory (dst: int64) (src: int64) (count: int64) : unit =
    if count > 0L && dst <> src then
        if dst < src || dst >= src + count then
            let mutable i = 0L
            while i + 8L <= count do
                ptrWrite64 (dst + i) (ptrRead64 (src + i))
                i <- i + 8L
            while i < count do
                ptrWrite8 (dst + i) (ptrRead8 (src + i))
                i <- i + 1L
        else
            let mutable i = count
            while i >= 8L do
                i <- i - 8L
                ptrWrite64 (dst + i) (ptrRead64 (src + i))
            while i > 0L do
                i <- i - 1L
                ptrWrite8 (dst + i) (ptrRead8 (src + i))

let private fillRawMemory (dst: int64) (count: int64) (v: byte) : unit =
    if count > 0L then
        let b = int64 v &&& 0xFFL
        let b2 = b ||| (b <<< 8)
        let b4 = b2 ||| (b2 <<< 16)
        let word = b4 ||| (b4 <<< 32)
        let mutable i = 0L
        while i + 8L <= count do
            ptrWrite64 (dst + i) word
            i <- i + 8L
        let bi = int v
        while i < count do
            ptrWrite8 (dst + i) bi
            i <- i + 1L

let private osAllocRaw (bytes: int64) : int64 =
    if bytes <= 0L then 0L
    else
#if RBT_NT
        let p = winVirtualAlloc 0L bytes WinMemCommitReserve WinPageReadWrite
        if validRange p bytes then p else 0L
#else
#if RBT_POSIX
        let allocFn = ptrRead64 (posixPagesAllocCell ())
        if allocFn = 0L then 0L
        else
            let pages = (bytes + PageBytes - 1L) / PageBytes
            if pages <= 0L then 0L
            else
                let p = callRaw3 allocFn 0L pages PosixProtReadWrite
                if validRange p (pages * PageBytes) then p else 0L
#else
        try
            let p = int64 (Marshal.AllocHGlobal(nativeint bytes))
            if validRange p bytes then
                zeroRawMemory p bytes
                p
            else 0L
        with _ -> 0L
#endif
#endif

let private osFreeRaw (addr: int64) (bytes: int64) : unit =
    if addr > 0L && bytes > 0L then
#if RBT_NT
        winVirtualFree addr 0L WinMemRelease |> ignore
#else
#if RBT_POSIX
        let freeFn = ptrRead64 (posixPagesFreeCell ())
        if freeFn <> 0L then
            let pages = (bytes + PageBytes - 1L) / PageBytes
            if pages > 0L then
                callRaw2 freeFn addr pages |> ignore
#else
        Marshal.FreeHGlobal(nativeint addr)
#endif
#endif

let private allocBacking (bytes: int64) : int64 =
    match customRawAlloc with
    | Some fn ->
        let p = fn bytes
        if validRange p bytes then p else 0L
    | None -> osAllocRaw bytes

let private freeBacking (addr: int64) (bytes: int64) : unit =
    match customRawFree with
    | Some fn -> fn addr bytes
    | None -> osFreeRaw addr bytes

// ---- Table Slot & Ticket Allocation -----------------------------------------

let private nextGen (g: int) : int =
    let n = g + 1
    if n <= 0 then 1 else n

let private allocSlot () : int =
    if slotFreeHead >= 0 then
        let id = slotFreeHead
        slotFreeHead <- slots.[id].NextFree
        slots.[id].NextFree <- -1
        id
    else
        let cap = slots.Length
        if slotCount >= cap then
            let newCap = if cap < 32 then 64 else cap * 2
            let grown : BufSlot[] = Array.zeroCreate newCap
            let mutable i = 0
            while i < cap do
                grown.[i] <- slots.[i]
                i <- i + 1
            while i < newCap do
                grown.[i] <- makeEmptySlot ()
                i <- i + 1
            slots <- grown
        let id = slotCount
        slotCount <- id + 1
        id

let private recycleSlot (id: int) : unit =
    let s = slots.[id]
    s.Active <- false
    s.Gen <- nextGen s.Gen
    s.Addr <- 0L
    s.Length <- 0L
    s.AllocBytes <- 0L
    s.RefCount <- 0
    s.ReleaseCookie <- 0L
    s.ReleaseFn <- None
    s.NextFree <- slotFreeHead
    slotFreeHead <- id

let private allocTicket (slotId: int) (slotGen: int) : int * int =
    let id =
        if ticketFreeHead >= 0 then
            let tid = ticketFreeHead
            ticketFreeHead <- tickets.[tid].NextFree
            tickets.[tid].NextFree <- -1
            tid
        else
            let cap = tickets.Length
            if ticketCount >= cap then
                let newCap = if cap < 64 then 128 else cap * 2
                let grown : OwnerTicket[] = Array.zeroCreate newCap
                let mutable i = 0
                while i < cap do
                    grown.[i] <- tickets.[i]
                    i <- i + 1
                while i < newCap do
                    grown.[i] <- makeEmptyTicket ()
                    i <- i + 1
                tickets <- grown
            let tid = ticketCount
            ticketCount <- tid + 1
            tid
    let t = tickets.[id]
    let g = nextGen t.Gen
    t.Gen <- g
    t.Active <- true
    t.SlotId <- slotId
    t.SlotGen <- slotGen
    id, g

let private packCookie (ticketId: int) (ticketGen: int) : int64 =
    ((int64 ticketGen &&& 0xFFFFFFFFL) <<< 32) ||| (int64 ticketId &&& 0xFFFFFFFFL)

let private unpackTicketId (cookie: int64) : int = int (cookie &&& 0xFFFFFFFFL)
let private unpackTicketGen (cookie: int64) : int = int ((cookie >>> 32) &&& 0xFFFFFFFFL)

// ---- Unified Decrement & Free Path ------------------------------------------

let private decrementSlot (slotId: int) (slotGen: int) : unit =
    if slotId >= 0 && slotId < slotCount then
        let s = slots.[slotId]
        if s.Active && s.Gen = slotGen then
            let rem = s.RefCount - 1
            if rem > 0 then
                s.RefCount <- rem
            else
                // Snapshot all fields and recycle slot BEFORE invoking free/callback
                // so re-entrant callbacks or allocations never observe stale state.
                let kind = s.Kind
                let addr = s.Addr
                let len = s.Length
                let allocBytes = s.AllocBytes
                let relCookie = s.ReleaseCookie
                let relFn = s.ReleaseFn
                recycleSlot slotId
                liveBuffers <- liveBuffers - 1
                liveBytes <- liveBytes - len
                if liveBytes < 0L then liveBytes <- 0L
                totalFrees <- totalFrees + 1L
                match kind with
                | BufKind.RawAlloc -> freeBacking addr allocBytes
                | BufKind.ShmMapped ->
                    match relFn with
                    | Some fn -> fn relCookie
                    | None -> ()
                | _ -> ()

/// Consume an owner ticket once. Returns true if the ticket was still active (not already released).
let private consumeTicket (ticketId: int) (ticketGen: int) : bool =
    if ticketId >= 0 && ticketId < ticketCount then
        let t = tickets.[ticketId]
        if t.Active && t.Gen = ticketGen then
            let slotId = t.SlotId
            let slotGen = t.SlotGen
            t.Active <- false
            t.SlotId <- -1
            t.SlotGen <- 0
            t.NextFree <- ticketFreeHead
            ticketFreeHead <- ticketId
            decrementSlot slotId slotGen
            true
        else
            false
    else
        false

// ---- Cleaner Table Growth & Draining ----------------------------------------

/// Grow the NativeHost cleaner & fired tables (requires bound heap window).
/// Allocates new off-heap memory first (outside the swap), then atomically copies
/// live CleanerCount entries and FiredCount entries under the heap lock with zero
/// allocations or safepoints during the swap.
let cleanerTableGrow () : bool =
#if RBT_NT || RBT_POSIX
    let ctx = boundCtx
    if ctx = 0L then false
    else
        let oldCap = ptrRead64 (ctx + HostOffCleanerCap)
        if oldCap >= MaxCleanerCap then false
        else
            let newCap = if oldCap < 64L then 128L else oldCap * 2L
            let clampedCap = if newCap > MaxCleanerCap then MaxCleanerCap else newCap
            let newBytes = clampedCap * 24L
            // Foreign allocation may temporarily suspend/release the heap lock.
            let newMem = osAllocRaw newBytes
            if newMem = 0L then false
            else
                // Back under heap lock: re-read all header fields fresh, copy without GC/safepoints.
                let curCap = ptrRead64 (ctx + HostOffCleanerCap)
                if curCap >= clampedCap then
                    osFreeRaw newMem newBytes
                    true
                else
                    let curBase = ptrRead64 (ctx + HostOffCleanerBase)
                    let curCount = ptrRead64 (ctx + HostOffCleanerCount)
                    let curFiredBase = ptrRead64 (ctx + HostOffFiredBase)
                    let curFiredCount = ptrRead64 (ctx + HostOffFiredCount)
                    let newFiredBase = newMem + clampedCap * 16L
                    // Copy active cleaner entries (16 bytes each: u64 ref, u64 cookie).
                    let mutable i = 0L
                    while i < curCount do
                        let srcOff = i * 16L
                        ptrWrite64 (newMem + srcOff) (ptrRead64 (curBase + srcOff))
                        ptrWrite64 (newMem + srcOff + 8L) (ptrRead64 (curBase + srcOff + 8L))
                        i <- i + 1L
                    // Copy pending fired cookies (8 bytes each).
                    let mutable f = 0L
                    while f < curFiredCount do
                        let fOff = f * 8L
                        ptrWrite64 (newFiredBase + fOff) (ptrRead64 (curFiredBase + fOff))
                        f <- f + 1L
                    // Publish new cleaner + fired tables in the NativeHost header page.
                    ptrWrite64 (ctx + HostOffCleanerBase) newMem
                    ptrWrite64 (ctx + HostOffFiredBase) newFiredBase
                    ptrWrite64 (ctx + HostOffCleanerCap) clampedCap
                    let prevMem = grownCleanerMem
                    let prevBytes = grownCleanerBytes
                    grownCleanerMem <- newMem
                    grownCleanerBytes <- newBytes
                    tableGrowCount <- tableGrowCount + 1L
                    // Free previous grown table only (never the original heap-window tail).
                    if prevMem <> 0L then osFreeRaw prevMem prevBytes
                    true
#else
    false
#endif

let private drainWeakFallback () : int =
    let mutable reclaimed = 0
#if RBT_NT || RBT_POSIX
    if weakCellCount > 0 then
        // Compact live weak cells first, staging dead tickets to a local array so
        // re-entrant callbacks cannot corrupt iteration over `weakCells`.
        let deadIds = Array.zeroCreate<int> weakCellCount
        let deadGens = Array.zeroCreate<int> weakCellCount
        let mutable deadCount = 0
        let mutable keep = 0
        let mutable i = 0
        while i < weakCellCount do
            let cell = weakCells.[i]
            if cell.KeyBits = 0 then
                deadIds.[deadCount] <- cell.TicketId
                deadGens.[deadCount] <- cell.TicketGen
                deadCount <- deadCount + 1
            else
                // Also drop cells whose ticket was already explicitly released so the table stays tight.
                let tid = cell.TicketId
                if tid >= 0 && tid < ticketCount && tickets.[tid].Active && tickets.[tid].Gen = cell.TicketGen then
                    if keep <> i then weakCells.[keep] <- cell
                    keep <- keep + 1
            i <- i + 1
        // Clear trailing references so old WeakCells can be collected.
        let mutable z = keep
        while z < weakCellCount do
            weakCells.[z] <- Unchecked.defaultof<WeakCell>
            z <- z + 1
        weakCellCount <- keep
        lastObservedGcCount <- rtGcCount 0L
        let mutable d = deadCount - 1
        while d >= 0 do
            if consumeTicket deadIds.[d] deadGens.[d] then
                cleanerFires <- cleanerFires + 1L
                reclaimed <- reclaimed + 1
            d <- d - 1
#else
    if hostWeakCount > 0 then
        let deadIds = Array.zeroCreate<int> hostWeakCount
        let deadGens = Array.zeroCreate<int> hostWeakCount
        let mutable deadCount = 0
        let mutable keep = 0
        let mutable i = 0
        while i < hostWeakCount do
            let e = hostWeaks.[i]
            let mutable target = Unchecked.defaultof<BufRef>
            if not (e.Ref.TryGetTarget(&target)) then
                deadIds.[deadCount] <- e.TicketId
                deadGens.[deadCount] <- e.TicketGen
                deadCount <- deadCount + 1
            else
                let tid = e.TicketId
                if tid >= 0 && tid < ticketCount && tickets.[tid].Active && tickets.[tid].Gen = e.TicketGen then
                    if keep <> i then hostWeaks.[keep] <- e
                    keep <- keep + 1
            i <- i + 1
        let mutable z = keep
        while z < hostWeakCount do
            hostWeaks.[z] <- Unchecked.defaultof<HostWeakEntry>
            z <- z + 1
        hostWeakCount <- keep
        let mutable d = deadCount - 1
        while d >= 0 do
            if consumeTicket deadIds.[d] deadGens.[d] then
                cleanerFires <- cleanerFires + 1L
                reclaimed <- reclaimed + 1
            d <- d - 1
#endif
    reclaimed

/// Drain all GC-fired cleaners, decrementing refcounts for any collected `BufRef`s
/// that were not explicitly released, and freeing backing memory when refcount reaches 0.
/// Returns the number of live owner references reclaimed by this drain.
let drainCleaners () : int =
    let mutable reclaimed = 0
#if RBT_NT || RBT_POSIX
    let ctx = boundCtx
    if ctx <> 0L then
        // Pop newest-first (exact os/rt.fs invariant): update FiredCount BEFORE invoking
        // consumeTicket/onZero so re-entrant allocations/collections only append cleanly.
        while ptrRead64 (ctx + HostOffFiredCount) > 0L do
            let last = ptrRead64 (ctx + HostOffFiredCount) - 1L
            let firedBase = ptrRead64 (ctx + HostOffFiredBase)
            let cookie = ptrRead64 (firedBase + last * 8L)
            ptrWrite64 (ctx + HostOffFiredCount) last
            let tid = unpackTicketId cookie
            let tgen = unpackTicketGen cookie
            if consumeTicket tid tgen then
                cleanerFires <- cleanerFires + 1L
                reclaimed <- reclaimed + 1
    // Also drain any weak cells (primary path when boundCtx = 0L, or pre-bind leftovers).
    if weakCellCount > 0 then
        reclaimed <- reclaimed + drainWeakFallback ()
#else
    reclaimed <- drainWeakFallback ()
#endif
    reclaimed

/// Fast O(1) check on allocation paths: drains only if GC actually fired cleaners.
let private drainIfPending () : unit =
#if RBT_NT || RBT_POSIX
    let ctx = boundCtx
    if ctx <> 0L then
        if ptrRead64 (ctx + HostOffFiredCount) > 0L then
            drainCleaners () |> ignore
    elif weakCellCount > 0 then
        if rtGcCount 0L <> lastObservedGcCount then
            drainWeakFallback () |> ignore
#else
    ()
#endif

/// Trigger a GC collection and immediately drain all fired cleaners.
let collectAndDrain () : int =
#if RBT_NT || RBT_POSIX
    rtGcCollect () |> ignore
    drainCleaners ()
#else
    GC.Collect()
    GC.WaitForPendingFinalizers()
    GC.Collect()
    drainCleaners ()
#endif

let private registerOwnerCleaner (owner: BufRef) (ticketId: int) (ticketGen: int) : bool =
#if RBT_NT || RBT_POSIX
    let ctx = boundCtx
    if ctx <> 0L then
        let cookie = packCookie ticketId ticketGen
        if rtCleanerAdd owner cookie = 1L then true
        else
            // 1. Drain already-fired entries to free FiredCount slots, then retry.
            drainCleaners () |> ignore
            if rtCleanerAdd owner cookie = 1L then true
            else
                // 2. Grow cleaner table (doubles CleanerCap), then retry.
                if cleanerTableGrow () && rtCleanerAdd owner cookie = 1L then true
                else
                    // 3. Last-resort backpressure: collect + drain + retry.
                    collectAndDrain () |> ignore
                    rtCleanerAdd owner cookie = 1L
    else
        let cell = weakCellNew owner ticketId ticketGen 0
        let cap = weakCells.Length
        if weakCellCount >= cap then
            let newCap = if cap < 64 then 128 else cap * 2
            let grown = Array.zeroCreate<WeakCell> newCap
            let mutable i = 0
            while i < cap do
                grown.[i] <- weakCells.[i]
                i <- i + 1
            weakCells <- grown
        weakCells.[weakCellCount] <- cell
        weakCellCount <- weakCellCount + 1
        true
#else
    let cap = hostWeaks.Length
    if hostWeakCount >= cap then
        let newCap = if cap < 64 then 128 else cap * 2
        let grown = Array.zeroCreate<HostWeakEntry> newCap
        let mutable i = 0
        while i < cap do
            grown.[i] <- hostWeaks.[i]
            i <- i + 1
        hostWeaks <- grown
    hostWeaks.[hostWeakCount] <- { Ref = System.WeakReference<BufRef>(owner); TicketId = ticketId; TicketGen = ticketGen }
    hostWeakCount <- hostWeakCount + 1
    true
#endif

// ---- Configuration & Binding ------------------------------------------------

/// Bind the external heap window start address (4 KiB aligned, as passed to `rbt_bind_heap`)
/// so `EnvBuf` uses the NativeHost cleaner table (`cleaner_add` + `FiredBase`/`FiredCount` +
/// automatic `cleanerTableGrow`). Verifies `NativeHost.MagicValue` ("RBTNHB01") before enabling.
let bindHeapWindow (windowStart: int64) : bool =
#if RBT_NT || RBT_POSIX
    // Touch module state first so __rbt_activate runs rt_heap_window_init before reading magic.
    let _ = boundCtx
    if windowStart <= 0L || (windowStart &&& 4095L) <> 0L then false
    else
        let ctx = windowStart + HeaderBytes - ContextSize
        if ptrRead64 (ctx + HostOffMagic) = NativeHostMagic then
            boundCtx <- ctx
            true
        else
            false
#else
    ignore windowStart
    false
#endif

#if RBT_POSIX
/// Register POSIX page allocator callbacks (same ABI as EnvironmentRuntime.startPages).
let setPosixPageAllocator (allocFn: int64) (freeFn: int64) : bool =
    if allocFn = 0L || freeFn = 0L then false
    else
        ptrWrite64 (posixPagesFreeCell ()) freeFn
        ptrWrite64 (posixPagesAllocCell ()) allocFn
        true
#endif

/// Override the off-heap RawAlloc backing allocator (e.g., for custom pools or test instrumentation).
let setRawAllocator (allocFn: int64 -> int64) (freeFn: int64 -> int64 -> unit) : unit =
    customRawAlloc <- Some allocFn
    customRawFree <- Some freeFn

/// Restore the default OS off-heap allocator (VirtualAlloc/VirtualFree on NT, pages on POSIX, HGlobal on host).
let clearRawAllocator () : unit =
    customRawAlloc <- None
    customRawFree <- None

/// Configure optional automatic GC+drain when live off-heap bytes reach `bytes` (0 disables).
let setPressureThreshold (bytes: int64) : unit =
    pressureThreshold <- if bytes > 0L then bytes else 0L

// ---- Public BufRef Construction, Retain & Release ---------------------------

let private createOwnerForSlot (slotId: int) (slotGen: int) : BufRef option =
    let tid, tgen = allocTicket slotId slotGen
    let owner =
        { SlotId = slotId
          SlotGen = slotGen
          TicketId = tid
          TicketGen = tgen
          Released = false }
    if registerOwnerCleaner owner tid tgen then
        Some owner
    else
        // Roll back ticket without decrementing refcount (caller handles rollback).
        let t = tickets.[tid]
        t.Active <- false
        t.SlotId <- -1
        t.SlotGen <- 0
        t.NextFree <- ticketFreeHead
        ticketFreeHead <- tid
        None

let private checkOffHeapPressure () : unit =
    drainIfPending ()
    if pressureThreshold > 0L && liveBytes >= pressureThreshold then
        collectAndDrain () |> ignore

/// Allocate a zero-initialized off-heap non-moving buffer wrapped in a GC-managed `BufRef`.
let allocRaw (bytes: int64) : BufRef option =
    if bytes <= 0L then None
    else
        checkOffHeapPressure ()
        let addr = allocBacking bytes
        if addr = 0L then
            // Reclaim any dead buffers and retry once under memory pressure.
            collectAndDrain () |> ignore
            let retryAddr = allocBacking bytes
            if retryAddr = 0L then None
            else
                let slotId = allocSlot ()
                let s = slots.[slotId]
                s.Active <- true
                s.Kind <- BufKind.RawAlloc
                s.Addr <- retryAddr
                s.Length <- bytes
                s.AllocBytes <- bytes
                s.RefCount <- 1
                s.ReleaseCookie <- 0L
                s.ReleaseFn <- None
                match createOwnerForSlot slotId s.Gen with
                | Some owner ->
                    liveBuffers <- liveBuffers + 1
                    liveBytes <- liveBytes + bytes
                    if liveBytes > peakBytes then peakBytes <- liveBytes
                    totalAllocs <- totalAllocs + 1L
                    Some owner
                | None ->
                    recycleSlot slotId
                    freeBacking retryAddr bytes
                    None
        else
            let slotId = allocSlot ()
            let s = slots.[slotId]
            s.Active <- true
            s.Kind <- BufKind.RawAlloc
            s.Addr <- addr
            s.Length <- bytes
            s.AllocBytes <- bytes
            s.RefCount <- 1
            s.ReleaseCookie <- 0L
            s.ReleaseFn <- None
            match createOwnerForSlot slotId s.Gen with
            | Some owner ->
                liveBuffers <- liveBuffers + 1
                liveBytes <- liveBytes + bytes
                if liveBytes > peakBytes then peakBytes <- liveBytes
                totalAllocs <- totalAllocs + 1L
                Some owner
            | None ->
                recycleSlot slotId
                freeBacking addr bytes
                None

/// Wrap an external / Shm/1 shared-memory buffer with a caller-supplied release callback
/// invoked once when the last `BufRef` reference drops to 0.
let wrapExternal (addr: int64) (bytes: int64) (releaseCookie: int64) (onZero: int64 -> unit) : BufRef option =
    if not (validRange addr bytes) then None
    else
        checkOffHeapPressure ()
        let slotId = allocSlot ()
        let s = slots.[slotId]
        s.Active <- true
        s.Kind <- BufKind.ShmMapped
        s.Addr <- addr
        s.Length <- bytes
        s.AllocBytes <- 0L
        s.RefCount <- 1
        s.ReleaseCookie <- releaseCookie
        s.ReleaseFn <- Some onZero
        match createOwnerForSlot slotId s.Gen with
        | Some owner ->
            liveBuffers <- liveBuffers + 1
            liveBytes <- liveBytes + bytes
            if liveBytes > peakBytes then peakBytes <- liveBytes
            totalAllocs <- totalAllocs + 1L
            Some owner
        | None ->
            recycleSlot slotId
            None

let private deadSentinel () : BufRef =
    { SlotId = -1; SlotGen = 0; TicketId = -1; TicketGen = 0; Released = true }

/// Try to create a new independent `BufRef` owning +1 refcount on the same underlying buffer,
/// registered with its own cleaner. Returns None if `b` is already released.
let tryRetain (b: BufRef) : BufRef option =
    if b.Released || b.SlotId < 0 || b.SlotId >= slotCount then None
    else
        let s = slots.[b.SlotId]
        if not s.Active || s.Gen <> b.SlotGen || s.RefCount <= 0 then None
        else
            s.RefCount <- s.RefCount + 1
            match createOwnerForSlot b.SlotId s.Gen with
            | Some owner -> Some owner
            | None ->
                s.RefCount <- s.RefCount - 1
                None

/// Create a new independent `BufRef` owning +1 refcount on the same underlying buffer,
/// registered with its own cleaner. If `b` is already released, returns a released sentinel.
let retain (b: BufRef) : BufRef =
    match tryRetain b with
    | Some owner -> owner
    | None -> deadSentinel ()

/// Optional deterministic immediate release (idempotent).
/// Marks `b` released so a later GC cleaner fire is a guaranteed no-op, decrements refcount
/// immediately, and frees / invokes `onZero` immediately when refcount hits 0.
let release (b: BufRef) : unit =
    if not b.Released then
        b.Released <- true
        if consumeTicket b.TicketId b.TicketGen then
            explicitReleases <- explicitReleases + 1L

// ---- Inspection Helpers -----------------------------------------------------

let private tryLiveSlot (b: BufRef) : BufSlot option =
    if b.Released || b.SlotId < 0 || b.SlotId >= slotCount then None
    else
        let s = slots.[b.SlotId]
        if s.Active && s.Gen = b.SlotGen && s.RefCount > 0 then Some s else None

let isLive (b: BufRef) : bool =
    (tryLiveSlot b).IsSome

let addr (b: BufRef) : int64 =
    match tryLiveSlot b with
    | Some s -> s.Addr
    | None -> 0L

let length (b: BufRef) : int64 =
    match tryLiveSlot b with
    | Some s -> s.Length
    | None -> 0L

let refCount (b: BufRef) : int =
    match tryLiveSlot b with
    | Some s -> s.RefCount
    | None -> 0

let kind (b: BufRef) : BufKind =
    match tryLiveSlot b with
    | Some s -> s.Kind
    | None -> BufKind.RawAlloc

let cleanerCapacity () : int64 =
#if RBT_NT || RBT_POSIX
    if boundCtx <> 0L then ptrRead64 (boundCtx + HostOffCleanerCap)
    else int64 weakCells.Length
#else
    int64 hostWeaks.Length
#endif

let stats () : BufStats =
#if RBT_NT || RBT_POSIX
    let useNative = boundCtx <> 0L
    let cap, cnt, fired =
        if useNative then
            ptrRead64 (boundCtx + HostOffCleanerCap),
            ptrRead64 (boundCtx + HostOffCleanerCount),
            ptrRead64 (boundCtx + HostOffFiredCount)
        else
            int64 weakCells.Length, int64 weakCellCount, 0L
#else
    let useNative = false
    let cap, cnt, fired = int64 hostWeaks.Length, int64 hostWeakCount, 0L
#endif
    { LiveBuffers = liveBuffers
      LiveBytes = liveBytes
      PeakBytes = peakBytes
      TotalAllocs = totalAllocs
      TotalFrees = totalFrees
      ExplicitReleases = explicitReleases
      CleanerFires = cleanerFires
      CleanerTableCap = cap
      CleanerTableCount = cnt
      CleanerFiredPending = fired
      CleanerTableGrows = tableGrowCount
      UsingNativeCleanerTable = useNative }

// ---- Zero-Copy Bounded Read/Write/Copy Helpers ------------------------------

let read8 (b: BufRef) (offset: int64) : int =
    match tryLiveSlot b with
    | Some s when boundsOk s.Length offset 1L -> ptrRead8 (s.Addr + offset) &&& 0xFF
    | _ -> -1

let write8 (b: BufRef) (offset: int64) (value: int) : bool =
    match tryLiveSlot b with
    | Some s when boundsOk s.Length offset 1L ->
        ptrWrite8 (s.Addr + offset) (value &&& 0xFF)
        true
    | _ -> false

let read16 (b: BufRef) (offset: int64) : int =
    match tryLiveSlot b with
    | Some s when boundsOk s.Length offset 2L -> ptrRead16 (s.Addr + offset) &&& 0xFFFF
    | _ -> -1

let write16 (b: BufRef) (offset: int64) (value: int) : bool =
    match tryLiveSlot b with
    | Some s when boundsOk s.Length offset 2L ->
        ptrWrite16 (s.Addr + offset) (value &&& 0xFFFF)
        true
    | _ -> false

let tryRead32 (b: BufRef) (offset: int64) : int option =
    match tryLiveSlot b with
    | Some s when boundsOk s.Length offset 4L -> Some (ptrRead32 (s.Addr + offset))
    | _ -> None

let read32 (b: BufRef) (offset: int64) : int =
    match tryLiveSlot b with
    | Some s when boundsOk s.Length offset 4L -> ptrRead32 (s.Addr + offset)
    | _ -> 0

let write32 (b: BufRef) (offset: int64) (value: int) : bool =
    match tryLiveSlot b with
    | Some s when boundsOk s.Length offset 4L ->
        ptrWrite32 (s.Addr + offset) value
        true
    | _ -> false

let tryRead64 (b: BufRef) (offset: int64) : int64 option =
    match tryLiveSlot b with
    | Some s when boundsOk s.Length offset 8L -> Some (ptrRead64 (s.Addr + offset))
    | _ -> None

let read64 (b: BufRef) (offset: int64) : int64 =
    match tryLiveSlot b with
    | Some s when boundsOk s.Length offset 8L -> ptrRead64 (s.Addr + offset)
    | _ -> 0L

let write64 (b: BufRef) (offset: int64) (value: int64) : bool =
    match tryLiveSlot b with
    | Some s when boundsOk s.Length offset 8L ->
        ptrWrite64 (s.Addr + offset) value
        true
    | _ -> false

/// Zero-copy bounded copy directly between two off-heap/shared buffers (overlap-safe).
let copyBytes (dst: BufRef) (dstOffset: int64) (src: BufRef) (srcOffset: int64) (count: int64) : bool =
    if count < 0L then false
    elif count = 0L then isLive dst && isLive src && dstOffset >= 0L && dstOffset <= length dst && srcOffset >= 0L && srcOffset <= length src
    else
        match tryLiveSlot dst, tryLiveSlot src with
        | Some d, Some s when boundsOk d.Length dstOffset count && boundsOk s.Length srcOffset count ->
            copyRawMemory (d.Addr + dstOffset) (s.Addr + srcOffset) count
            true
        | _ -> false

/// Bounded byte fill directly on off-heap/shared buffer memory.
let fillBytes (dst: BufRef) (offset: int64) (count: int64) (value: byte) : bool =
    if count < 0L then false
    elif count = 0L then isLive dst && offset >= 0L && offset <= length dst
    else
        match tryLiveSlot dst with
        | Some d when boundsOk d.Length offset count ->
            fillRawMemory (d.Addr + offset) count value
            true
        | _ -> false

/// Bounded zero-copy ingress from a validated raw native address into a `BufRef`.
let copyFromRaw (dst: BufRef) (dstOffset: int64) (srcAddr: int64) (count: int64) : bool =
    if count < 0L then false
    elif count = 0L then isLive dst && dstOffset >= 0L && dstOffset <= length dst
    elif not (validRange srcAddr count) then false
    else
        match tryLiveSlot dst with
        | Some d when boundsOk d.Length dstOffset count ->
            copyRawMemory (d.Addr + dstOffset) srcAddr count
            true
        | _ -> false

/// Bounded zero-copy egress from a `BufRef` to a validated raw native address.
let copyToRaw (src: BufRef) (srcOffset: int64) (dstAddr: int64) (count: int64) : bool =
    if count < 0L then false
    elif count = 0L then isLive src && srcOffset >= 0L && srcOffset <= length src
    elif not (validRange dstAddr count) then false
    else
        match tryLiveSlot src with
        | Some s when boundsOk s.Length srcOffset count ->
            copyRawMemory dstAddr (s.Addr + srcOffset) count
            true
        | _ -> false
