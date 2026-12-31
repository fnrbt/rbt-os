[<AutoOpen>]
module Addr

// ============================================================================
// Typed addresses and handles (track RC). This is the only file that turns
// typed addresses into the raw int arguments of the ptr*/port* intrinsics.
//
// Model (32-bit heap offsets):
// - F# `int` is a standard 32-bit int. Counters, indices, sizes up to 2 GiB,
//   flags, pids, handles.
// - A GC object is an ordinary F# reference. Under rbt it is a 32-bit offset
//   from the proc's heap base, meaningless outside that proc. It never appears
//   as a number.
// - Anything that names memory outside the GC heap is a 64-bit value with a
//   unit, so it cannot be mixed with ints or with another kind of address
//   without an explicit, greppable conversion:
//     PAddr    physical address (page allocator, page tables, BARs as read)
//     KPtr     kernel-virtual address of raw memory: rings, msgs, buf pages,
//              page tables, stacks, ctx blocks. Identity-mapped today, so
//              numerically KPtr = PAddr.
//     MmioBase a mapped device register window. Reached only through mmio*
//              (never ptr*), so MMIO accesses stay greppable and can later be
//              routed through grants.
//     DmaAddr  a bus address written into device descriptors. Today it equals
//              PAddr (no IOMMU); an IOMMU would make it per-device.
// - Handles are 32-bit ints with a unit, valid across procs and checked by
//   their owner (opaque here; the layout lives in ipc.fs): BufH, MsgH (M6),
//   RingH (M6), Pid.
//
// Who may hold what (enforced by which prelude/modules a proc's files see,
// plus rbt's ref-escape verifier; native procs run in ring 0, so for them this
// is type discipline, not hardware):
//   kernel (PID 0)         everything; it is the only code that converts
//                          PAddr <-> KPtr and creates MmioBase/DmaAddr.
//   native driver procs    MmioBase for granted BARs, DmaAddr and KPtr for bufs
//                          and rings they hold, handles. No PAddr arithmetic.
//   normal procs           handles only (BufH, RingH, MsgH, Pid). Buf bytes are
//   (apps, services,       reached through checked bufRd*/bufWr* or a typed
//    compositor clients)   struct view on a buf; there is no raw pointer type.
//   isolated procs         like normal procs, enforced by the MMU; bufs are
//   (ring 3)               mapped at a user VA by the kernel (bufMapUser).
//
// ============================================================================

// Layer v1 (RC.13): every access and conversion below goes through module Raw (os/raw.fs);
// rawWord stays as the legacy name of Raw.word for interim RC-HOT callers.
let rawWord (x: int64) = Raw.word x

/// Marks a [<Struct>] record as a typed view of raw memory (an overlay at an
/// address, via kStruct/mmioStruct/structAt) rather than a value type.
type RawOverlayAttribute() =
    inherit System.Attribute()

[<Measure>] type paddr
[<Measure>] type kva
[<Measure>] type mmio
[<Measure>] type dma
[<Measure>] type bufh
[<Measure>] type msgh
[<Measure>] type ringh
[<Measure>] type pid

type PAddr = int64<paddr>
type KPtr = int64<kva>
type MmioBase = int64<mmio>
type DmaAddr = int64<dma>
type BufH = int<bufh>
type MsgH = int<msgh>
type RingH = int<ringh>
type Pid = int<pid>

// ---- construction and conversion (kernel-only in the target model) --------
let kptrNull : KPtr = 0L<kva>
let paddrOf (raw: int64) : PAddr = raw * 1L<paddr>
let kptrOf (raw: int64) : KPtr = raw * 1L<kva>
let mmioOf (raw: int64) : MmioBase = raw * 1L<mmio>
/// Identity map: a physical address is its own kernel-virtual address.
let kvaOfPaddr (p: PAddr) : KPtr = Raw.physToKva (int64 p) * 1L<kva>
let paddrOfKva (k: KPtr) : PAddr = Raw.kvaToPhys (int64 k) * 1L<paddr>
/// Bus address for DMA (no IOMMU yet).
let dmaOfKva (k: KPtr) : DmaAddr = Raw.kvaToDma (int64 k) * 1L<dma>
let dmaRaw (d: DmaAddr) : int64 = int64 d
let dmaOfPaddr (p: PAddr) : DmaAddr = Raw.physToDma (int64 p) * 1L<dma>
// A device-side address that never was a KVA (e.g. a GPU's local-memory base plus an offset).
// The raw value comes from the device (BAR/register), not from a CPU pointer. (RC.10)
let dmaOfDevice (raw: int64) : DmaAddr = raw * 1L<dma>
let dmaAdd (d: DmaAddr) (off: int64<bytes>) : DmaAddr = d + int64 off * 1L<dma>
let bufH (raw: int) : BufH = raw * 1<bufh>
let bufRaw (h: BufH) : int = int h

// ---- offsets ----------------------------------------------------------------
// Offsets are int<bytes> (int64<bytes> for kAddL/kDiff) in every signature (user's units rule, RC.22);
// plain int only inside these bodies (lyrKAt).
let lyrKAt (k: KPtr) (off: int<bytes>) : int64 = int64 k + int64 (int off)
let kAdd (k: KPtr) (off: int<bytes>) : KPtr = kptrOf (lyrKAt k off)
let kAddL (k: KPtr) (off: int64<bytes>) : KPtr = kptrOf (int64 k + int64 off)
let kDiff (a: KPtr) (b: KPtr) : int64<bytes> = (int64 a - int64 b) * 1L<bytes>

// ---- raw memory (KPtr) --------------------------------------------------------
let kRd8 (k: KPtr) (off: int<bytes>) : int = Raw.rd8 (lyrKAt k off)
let kRd16 (k: KPtr) (off: int<bytes>) : int = Raw.rd16 (lyrKAt k off)
let kRd32 (k: KPtr) (off: int<bytes>) : int = Raw.rd32 (lyrKAt k off)
let kRd64 (k: KPtr) (off: int<bytes>) : int64 = Raw.rd64 (lyrKAt k off)
let kWr8 (k: KPtr) (off: int<bytes>) (v: int) = Raw.wr8 (lyrKAt k off) v
let kWr16 (k: KPtr) (off: int<bytes>) (v: int) = Raw.wr16 (lyrKAt k off) v
let kWr32 (k: KPtr) (off: int<bytes>) (v: int) = Raw.wr32 (lyrKAt k off) v
let kWr64 (k: KPtr) (off: int<bytes>) (v: int64) = Raw.wr64 (lyrKAt k off) v
/// A pointer-valued 64-bit slot (page-table entries, list links in raw memory).
let kRdPtr (k: KPtr) (off: int<bytes>) : KPtr = kRd64 k off * 1L<kva>
let kWrPtr (k: KPtr) (off: int<bytes>) (v: KPtr) = kWr64 k off (int64 v)
let kWrDma (k: KPtr) (off: int<bytes>) (d: DmaAddr) = kWr64 k off (dmaRaw d)

// ---- MMIO (MmioBase + register offset) -----------------------------------------
let mmioRd8 (m: MmioBase) (reg: int) : int = Raw.rd8 (int64 m + int64 reg)
let mmioRd16 (m: MmioBase) (reg: int) : int = Raw.rd16 (int64 m + int64 reg)
let mmioRd32 (m: MmioBase) (reg: int) : int = Raw.rd32 (int64 m + int64 reg)
let mmioRd64 (m: MmioBase) (reg: int) : int64 = Raw.rd64 (int64 m + int64 reg)
let mmioWr8 (m: MmioBase) (reg: int) (v: int) = Raw.wr8 (int64 m + int64 reg) v
let mmioWr16 (m: MmioBase) (reg: int) (v: int) = Raw.wr16 (int64 m + int64 reg) v
let mmioWr32 (m: MmioBase) (reg: int) (v: int) = Raw.wr32 (int64 m + int64 reg) v
let mmioWr64 (m: MmioBase) (reg: int) (v: int64) = Raw.wr64 (int64 m + int64 reg) v

// ---- struct overlays --------------------------------------------------------
// [<Struct>] records stay raw 64-bit address overlays. Typed entry points:
//   kStruct<'T>    raw memory (descriptors, rings, msg payloads)
//   mmioStruct<'T> device register blocks
// Both lower to structAt, so field access stays ptr_readN at base + offset.
let kStruct<'T> (k: KPtr) : 'T = Raw.structAt<'T> (int64 k)
let mmioStruct<'T> (m: MmioBase) : 'T = Raw.structAt<'T> (int64 m)

// ---- R0 follow-up (RC.2): helpers asked for by porting tracks ---------------
/// The raw address for an intrinsic that takes an untyped address (crypto_*, memory
/// helpers outside addr.fs). The one place that changes when the intrinsics' address
/// parameters become int64 under int32 semantics; never strip a KPtr with `int k` elsewhere.
let kRaw (k: KPtr) = Raw.word (int64 k)
/// Atomic exchange of the 64-bit word at k+off; returns the old value.
let kXchg64 (k: KPtr) (off: int<bytes>) (v: int64) : int64 = Raw.xchg64 (lyrKAt k off) v
let internal kAtomicOr64 (k: KPtr) (off: int<bytes>) (mask: int64) = Raw.atomicOr64 (lyrKAt k off) mask
let mutable private atomicAnd64Code = 0L
let mutable private atomicXadd64Code = 0L
let internal atomicStubsInit (andCode: int64) (xaddCode: int64) =
    atomicAnd64Code <- andCode
    atomicXadd64Code <- xaddCode
[<NoPreempt>]
let internal kAtomicAnd64 (k: KPtr) (off: int<bytes>) (mask: int64) =
    let a = lyrKAt k off
    if atomicAnd64Code <> 0L then Raw.callRaw2 atomicAnd64Code a mask |> ignore
    else Raw.wr64 a (Raw.rd64 a &&& mask)
[<NoPreempt>]
let internal kAtomicXadd64 (k: KPtr) (off: int<bytes>) (delta: int64) : int64 =
    let a = lyrKAt k off
    if atomicXadd64Code <> 0L then Raw.callRaw2 atomicXadd64Code a delta
    else
        let old = Raw.rd64 a
        Raw.wr64 a (old + delta)
        old
/// True for kptrNull. (RC.30)
let kIsNull (k: KPtr) : bool = int64 k = 0L
/// A spin lock is one zeroed 64-bit word in raw memory (kStaticBlock/kScratch/a page; never an object's
/// slot). 0 = free, 1 = held. Not re-entrant; interrupts untouched.
type SpinLock = KPtr
let mutable private spinDepthArea = 0L
let mutable private cpuIdOpCode = 0L
let spinDepthInit (area: KPtr) = spinDepthArea <- int64 area
let internal cpuIdOpInit (code: int64) = cpuIdOpCode <- code
/// Hardware CPU id (xAPIC id on x86_64, MPIDR affinity on ARM64). Area +32
/// caches id + 1 on a one-vCPU native guest. 0, or no area yet, queries HAL/LAPIC.
[<NoPreempt>]
let internal spinLapicId () : int =
    let a = spinDepthArea
    let cached = if a = 0L then 0 else Raw.rd32 (a + 32L)
    if cached <> 0 then cached - 1
    elif cpuIdOpCode <> 0L then int (Raw.callRaw1 cpuIdOpCode 0L &&& 0xFFL)
    else (Raw.rd32 0xFEE00020L >>> 24) &&& 0xFF
[<NoPreempt>]
let spinDepthDelta (delta: int64) =
    let a = spinDepthArea
    if a <> 0L then
        let lapicId = spinLapicId ()
        let idx = Raw.rd8 (a + 256L + int64 lapicId) - 1
        if idx >= 0 then
            let p = a + 4096L + int64 idx * 256L + 160L
            if atomicXadd64Code <> 0L then
                let prev = Raw.callRaw2 atomicXadd64Code p delta
                if prev + delta < 0L then Raw.wr64 p 0L
            else
                let v = Raw.rd64 p + delta
                Raw.wr64 p (if v < 0L then 0L else v)
[<NoPreempt>]
let spinLockK (l: SpinLock) =
    spinDepthDelta 1L
    while Raw.xchg64 (int64 l) 1L <> 0L do Raw.pause ()
[<NoPreempt>]
let spinUnlockK (l: SpinLock) =
    Raw.xchg64 (int64 l) 0L |> ignore
    spinDepthDelta -1L
/// Low and high 32 bits of a device address, for split descriptor fields.
let dmaLo32 (d: DmaAddr) : int = int (dmaRaw d &&& 0xFFFFFFFFL)
let dmaHi32 (d: DmaAddr) : int = int (dmaRaw d >>> 32)
/// Raw address of a heap object (the one sanctioned use of objAddr; its meaning
/// is re-defined by the rbt runtime, so keep every such use behind this helper).
// kptrOfObj: the address of a heap object, for handing a whole object to code that treats it as
// opaque (identity only, never dereferenced). NEVER on an array (or string) used as raw memory, nor as a
// lock cell or anything another proc/CPU reads by address:
// element offsets depend on the runtime, and objects move. Raw memory and shared cells come from
// pageAllocK / a raw block with kRd*/kWr* or a RawOverlay record. (RC.10)
let kptrOfObj (x: 'a) : KPtr = kptrOf (Raw.objAddr x)
/// Raw zeroed scratch memory where there is no page allocator (layer tests, early boot): n bytes,
/// page-aligned when n >= 4096 else 16-byte aligned, never freed. kptrNull when the 256 KiB scratch block is
/// exhausted or the compiler has none. Never derive raw memory from an object's address. (RC.28)
let kScratch (n: int<bytes>) : KPtr = kptrOf (Raw.scratch (int n))
// Bound the distance between compiler-inserted preemption checks to 32 KiB.
// A normal framebuffer row needs just one bulk instruction and a possible tail.
let internal kForwardBytes (dst: KPtr) (src: KPtr) (n: int64) =
    let mutable i = 0L
    while n - i >= 8L do
        let words = min 4096L ((n - i) >>> 3)
        Raw.copyWords (int64 dst + i) (int64 src + i) (int words)
        i <- i + (words <<< 3)
    if n - i >= 4L then
        Raw.wr32 (int64 dst + i) (Raw.rd32 (int64 src + i))
        i <- i + 4L
    while i < n do
        Raw.wr8 (int64 dst + i) (Raw.rd8 (int64 src + i))
        i <- i + 1L

// Reopen the rooted array inside each non-collecting chunk. Do not turn
// the source into a KPtr: the next iteration may follow a collection.
let kCopyArrayBytes (dst: KPtr) (src: byte[]) first count =
    if first < 0 || count < 0 || first > src.Length - count then failwith "invalid byte slice"
    let mutable i = 0
    while i < count do
        let n = min 32768 (count - i)
        Raw.copyBytesFrom src (int64 (first + i)) (int64 dst + int64 i) n
        i <- i + n

let kCopyPixels (dst: KPtr) (src: uint32[]) first count =
    if first < 0 || count < 0 || first > src.Length - count then failwith "invalid pixel slice"
    let mutable i = 0
    while i < count do
        let n = min 8192 (count - i)
        Raw.copyPixelsFrom src (int64 (first + i) * 4L) (int64 dst + int64 i * 4L) (n * 4)
        i <- i + n

let internal kMoveBytes (dst: KPtr) (src: KPtr) (n: int64) =
    let d = int64 dst
    let s = int64 src
    if d > s && d - s < n then
        // Copy backwards without setting DF: interrupts may arrive at any point.
        let mutable i = n
        while i >= 8L do
            i <- i - 8L
            Raw.wr64 (d + i) (Raw.rd64 (s + i))
        while i > 0L do
            i <- i - 1L
            Raw.wr8 (d + i) (Raw.rd8 (s + i))
    elif d <> s && n > 0L then kForwardBytes dst src n

let internal kFillDwords (k: KPtr) (count: int64) (value: int) =
    let mutable i = 0L
    while i < count do
        let chunk = min (count - i) 8192L
        Raw.fill32 (int64 k + (i <<< 2)) value (int chunk)
        i <- i + chunk

let internal kClearBytes (k: KPtr) (n: int64) =
    kFillDwords k (n >>> 2) 0
    let mutable i = max 0L (n &&& ~~~3L)
    while i < n do
        Raw.wr8 (int64 k + i) 0
        i <- i + 1L

/// Overlap-safe, including when the distance is less than one word.
let kCopy (dst: KPtr) (src: KPtr) (n: int<bytes>) = kMoveBytes dst src (int64 n)
let kZero (k: KPtr) (n: int<bytes>) = kClearBytes k (int64 n)

// ---- fresh managed stacks (shared by every native target) ----------------------
/// RuntimeContext size: heap base = ctx + rtCtxBytes.
[<Literal>]
let rtCtxBytes = 1584L
[<Literal>]
let rtStackCanary = 0x5AFEC0DE0B0075L
/// Arm the canary at the stack floor (lowest address of the stack area).
let rtStackCanarySet (floor: KPtr) = if int64 floor <> 0L then kWr64 floor 0<bytes> rtStackCanary
/// A fresh stack for process_switch: the 16-byte entry record [rt_proc_entry; 0] at its top, which the
/// first switch consumes, and the canary at its floor. The 24-byte save record is [SP; FP; R3]
/// (R3 = the runtime's virtual register), with R3 = the closure (absolute), which rt_proc_entry calls.
let rtStackPrepare (save: int64) (floor: int64) (bytes: int64) (ctx: int64) (closureRef: int64) =
    rtStackCanarySet (kptrOf floor)
    let top = kptrOf (floor + bytes - 16L)
    kWr64 top 0<bytes> (Raw.procEntryAddr ())
    kWr64 top 8<bytes> 0L
    let record = kptrOf save
    kWr64 record 0<bytes> (int64 top)
    kWr64 record 8<bytes> 0L
    let hb = Raw.rd64 (ctx + 48L)
    kWr64 record 16<bytes> ((if hb <> 0L then hb else ctx + rtCtxBytes) + closureRef)
