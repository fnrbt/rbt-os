// v1 DECISION (main, 2026-12-16): every layer signature uses int<bytes> (int64<bytes>, int<pages>, int<sectors>);
// plain int only inside layer bodies. Implemented for addr.fs by RC.22 (flag day; scripts/retype_offsets.py).
/// addr.fs: typed addresses. The ONLY place that knows a kernel VA, a physical address, an MMIO VA and a device
/// address are 64-bit numbers and how they convert. Measured int64; no +/- on them outside this file; no
/// abbreviations. (Existing API from RC.5/RC.10 kept; listed here for completeness.)
[<AutoOpen>]
module Addr
[<Measure>] type paddr
[<Measure>] type kva
[<Measure>] type mmio
[<Measure>] type dma
type PAddr = int64<paddr>      // physical
type KPtr = int64<kva>         // kernel virtual (identity-mapped today; the type keeps that an implementation detail)
type MmioBase = int64<mmio>    // mapped register block
// Handles (measured ints, declared here so every layer file can use them): BufH = int<bufh>, MsgH = int<msgh>,
// RingH = int<ringh>, Pid = int<pid>
type DmaAddr = int64<dma>      // device-visible bus address (IOMMU-ready; may carry device flag bits, e.g. LMEM bit 60)
val kptrNull : KPtr
val kAdd : KPtr -> int<bytes> -> KPtr
val kAddL : KPtr -> int64<bytes> -> KPtr
val kDiff : KPtr -> KPtr -> int64<bytes>
val kIsNull : KPtr -> bool
val kvaOfPaddr : PAddr -> KPtr
val paddrOfKva : KPtr -> PAddr
val dmaOfKva : KPtr -> DmaAddr
val dmaOfPaddr : PAddr -> DmaAddr                       // (J3)
val dmaOfDevice : int64 -> DmaAddr                      // device-local address incl. flag bits (RC.10)
val dmaAdd : DmaAddr -> int64<bytes> -> DmaAddr
val dmaLo32 : DmaAddr -> int
val dmaHi32 : DmaAddr -> int
// Kernel memory access through a KPtr: allowed in drivers (typed, bounds are the caller's), but prefer RawOverlay
// records (mem.fs overlayAt) for anything with more than two fields.
val kRd8 : KPtr -> int<bytes> -> int
val kRd16 : KPtr -> int<bytes> -> int
val kRd32 : KPtr -> int<bytes> -> int
val kRd64 : KPtr -> int<bytes> -> int64
val kWr8 : KPtr -> int<bytes> -> int -> unit
val kWr16 : KPtr -> int<bytes> -> int -> unit
val kWr32 : KPtr -> int<bytes> -> int -> unit
val kWr64 : KPtr -> int<bytes> -> int64 -> unit
val kRdPtr : KPtr -> int<bytes> -> KPtr
val kWrPtr : KPtr -> int<bytes> -> KPtr -> unit
val kRdDma : KPtr -> int<bytes> -> DmaAddr
val kWrDma : KPtr -> int<bytes> -> DmaAddr -> unit
// Atomics and locks on a KPtr word (T)
val kXchg64 : KPtr -> int64 -> int64
val kCas64 : KPtr -> int64 -> int64 -> bool
type SpinLock = KPtr
val spinLockK : SpinLock -> unit
val spinUnlockK : SpinLock -> unit
val spinLockIrq : SpinLock -> int64                     // cli + lock; returns saved flags (RB7)
val spinUnlockIrq : SpinLock -> int64 -> unit
// Layer-internal escape (RC-HOT loops inside layer files only; NOT callable from drivers once Raw is enforced,
// because kRaw lives in module Raw at the flip):
//   Raw.kRaw : KPtr -> int64
val kScratch : n: int<bytes> -> KPtr       // RC.28: zeroed scratch (tests, early boot); see Raw.scratch
