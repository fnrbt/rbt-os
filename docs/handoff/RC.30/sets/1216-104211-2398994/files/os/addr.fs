[<AutoOpen>]
module Addr

// ============================================================================
// Typed addresses and handles (track RC). This is the only file that turns
// typed addresses into the raw int arguments of the ptr*/port* intrinsics.
//
// Model (target: rbt-compiler, 32-bit heap offsets; interim: fsc):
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
// Under fsc today every value is 64-bit, so these are all plain int64 at run
// time (FCS erases units of measure; K: zero cost). Intrinsic address and 64-bit
// word parameters are `int` under fsc's default prelude (64-bit there) and
// `int64` under the int32 preludes (fsc --int32, rbt), which define ADDR64.
// `rawWord` below is the only place that difference shows.
// ============================================================================

// The type intrinsics take for addresses and 64-bit words (see the header).
// (No type abbreviation on purpose: fsc 5c60d58c aborts on arithmetic through one.)
// Layer v1 (RC.13): every access and conversion below goes through module Raw (os/raw.fs);
// rawWord stays as the legacy name of Raw.word for interim RC-HOT callers.
let rawWord (x: int64) = Raw.word x

/// Marks a [<Struct>] record as a typed view of raw memory (an overlay at an
/// address, via kStruct/mmioStruct/structAt) rather than a value type. fsc
/// treats every [<Struct>] record that way and ignores this attribute; the rbt
/// front end requires it (standard F# struct semantics everywhere else).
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
/// True for kptrNull. (RC.30)
let kIsNull (k: KPtr) : bool = int64 k = 0L
/// A spin lock is one zeroed 64-bit word in raw memory (kStaticBlock/kScratch/a page; never an object's
/// slot). 0 = free, 1 = held. Not re-entrant; interrupts untouched (spinLockIrq waits for fsc's flags read).
type SpinLock = KPtr
let spinLockK (l: SpinLock) =
    while Raw.xchg64 (int64 l) 1L <> 0L do Raw.pause ()
let spinUnlockK (l: SpinLock) = Raw.xchg64 (int64 l) 0L |> ignore
/// Low and high 32 bits of a device address, for split descriptor fields.
let dmaLo32 (d: DmaAddr) : int = int (dmaRaw d &&& 0xFFFFFFFFL)
let dmaHi32 (d: DmaAddr) : int = int (dmaRaw d >>> 32)
/// Raw address of a heap object (the one sanctioned use of objAddr; its meaning
/// is re-defined by the rbt runtime, so keep every such use behind this helper).
// kptrOfObj: the address of a heap object, for handing a whole object to code that treats it as
// opaque (identity only, never dereferenced). NEVER on an array (or string) used as raw memory, nor as a
// lock cell or anything another proc/CPU reads by address:
// element offsets are compiler-specific (fsc: +16 header, 8-byte slots; rbt: its own header and
// natural element widths, e.g. 4-byte int), and rbt objects move. Raw memory and shared cells come from
// pageAllocK / a raw block with kRd*/kWr* or a RawOverlay record. (RC.10)
let kptrOfObj (x: 'a) : KPtr = kptrOf (Raw.objAddr x)
/// Raw zeroed scratch memory where there is no page allocator (layer tests, early boot): n bytes,
/// page-aligned when n >= 4096 else 16-byte aligned, never freed. kptrNull when the 256 KiB scratch block is
/// exhausted or the compiler has none. Never derive raw memory from an object's address. (RC.28)
let kScratch (n: int<bytes>) : KPtr = kptrOf (Raw.scratch (int n))
/// Copy n bytes from src to dst; overlapping ranges are copied as if through a temporary (memmove).
/// Kernel buffers over 2 GB: mem.fs kCopyL. (RC.30: was not overlap-safe)
let kCopy (dst: KPtr) (src: KPtr) (n: int<bytes>) =
    let nb = int n
    let d = int64 dst
    let s = int64 src
    if d > s && d < s + int64 nb then
        let mutable i = nb - 1
        while i >= 0 do
            Raw.wr8 (d + int64 i) (Raw.rd8 (s + int64 i))
            i <- i - 1
    else
        let n8 = nb &&& ~~~7
        let mutable i = 0
        while i < n8 do
            Raw.wr64 (d + int64 i) (Raw.rd64 (s + int64 i))
            i <- i + 8
        while i < nb do
            Raw.wr8 (d + int64 i) (Raw.rd8 (s + int64 i))
            i <- i + 1
/// Zero exactly n bytes at k (8 bytes at a time, byte tail).
let kZero (k: KPtr) (n: int<bytes>) =
    let nb = int n
    let n8 = nb &&& ~~~7
    let mutable i = 0
    while i < n8 do
        Raw.wr64 (int64 k + int64 i) 0L
        i <- i + 8
    while i < nb do
        Raw.wr8 (int64 k + int64 i) 0
        i <- i + 1
