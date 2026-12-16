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
// time (FCS erases units of measure; K: zero cost). The `int k` calls below are
// no-ops under fsc's 64-bit int and must become int64 intrinsic arguments in
// the same change that gives fsc --int32 semantics (K item 1f).
// ============================================================================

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
let kvaOfPaddr (p: PAddr) : KPtr = int64 p * 1L<kva>
let paddrOfKva (k: KPtr) : PAddr = int64 k * 1L<paddr>
/// Bus address for DMA (no IOMMU yet).
let dmaOfKva (k: KPtr) : DmaAddr = int64 k * 1L<dma>
let dmaRaw (d: DmaAddr) : int64 = int64 d
let bufH (raw: int) : BufH = raw * 1<bufh>
let bufRaw (h: BufH) : int = int h

// ---- offsets ----------------------------------------------------------------
// fsc note: arithmetic operators directly on unit-typed values (k + x<kva>, a - b)
// crash fsc-compiled code today, so strip the unit, compute in int64, re-tag.
let kAdd (k: KPtr) (off: int) : KPtr = kptrOf (int64 k + int64 off)
let kAddL (k: KPtr) (off: int64) : KPtr = kptrOf (int64 k + off)
let kDiff (a: KPtr) (b: KPtr) : int64 = int64 a - int64 b

// ---- raw memory (KPtr) --------------------------------------------------------
let kRd8 (k: KPtr) (off: int) : int = ptrRead8 (int (kAdd k off))
let kRd16 (k: KPtr) (off: int) : int = ptrRead16 (int (kAdd k off))
let kRd32 (k: KPtr) (off: int) : int = ptrRead32 (int (kAdd k off))
let kRd64 (k: KPtr) (off: int) : int64 = int64 (ptrRead64 (int (kAdd k off)))
let kWr8 (k: KPtr) (off: int) (v: int) = ptrWrite8 (int (kAdd k off)) v
let kWr16 (k: KPtr) (off: int) (v: int) = ptrWrite16 (int (kAdd k off)) v
let kWr32 (k: KPtr) (off: int) (v: int) = ptrWrite32 (int (kAdd k off)) v
let kWr64 (k: KPtr) (off: int) (v: int64) = ptrWrite64 (int (kAdd k off)) (int v)
/// A pointer-valued 64-bit slot (page-table entries, list links in raw memory).
let kRdPtr (k: KPtr) (off: int) : KPtr = kRd64 k off * 1L<kva>
let kWrPtr (k: KPtr) (off: int) (v: KPtr) = kWr64 k off (int64 v)

// ---- MMIO (MmioBase + register offset) -----------------------------------------
let mmioRd8 (m: MmioBase) (reg: int) : int = ptrRead8 (int (int64 m + int64 reg))
let mmioRd16 (m: MmioBase) (reg: int) : int = ptrRead16 (int (int64 m + int64 reg))
let mmioRd32 (m: MmioBase) (reg: int) : int = ptrRead32 (int (int64 m + int64 reg))
let mmioRd64 (m: MmioBase) (reg: int) : int64 = int64 (ptrRead64 (int (int64 m + int64 reg)))
let mmioWr8 (m: MmioBase) (reg: int) (v: int) = ptrWrite8 (int (int64 m + int64 reg)) v
let mmioWr16 (m: MmioBase) (reg: int) (v: int) = ptrWrite16 (int (int64 m + int64 reg)) v
let mmioWr32 (m: MmioBase) (reg: int) (v: int) = ptrWrite32 (int (int64 m + int64 reg)) v
let mmioWr64 (m: MmioBase) (reg: int) (v: int64) = ptrWrite64 (int (int64 m + int64 reg)) (int v)

// ---- struct overlays --------------------------------------------------------
// [<Struct>] records stay raw 64-bit address overlays. Typed entry points:
//   kStruct<'T>    raw memory (descriptors, rings, msg payloads)
//   mmioStruct<'T> device register blocks
// Both lower to structAt, so field access stays ptr_readN at base + offset.
let kStruct<'T> (k: KPtr) : 'T = structAt<'T> (int k)
let mmioStruct<'T> (m: MmioBase) : 'T = structAt<'T> (int m)
