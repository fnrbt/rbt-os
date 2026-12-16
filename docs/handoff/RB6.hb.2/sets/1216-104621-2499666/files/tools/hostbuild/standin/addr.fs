// STAND-IN for os/addr.fs, from layer/v1/addr.fsi. Conversions go through Raw only (agreed with RC).
[<AutoOpen>]
module Addr
open Raw
/// Marks a [<Struct>] record as a raw-memory overlay (rbt RawOverlay; the host build generates a class).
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

let kptrNull : KPtr = 0L<kva>
let kAdd (k: KPtr) (b: int<bytes>) : KPtr = k + int64 b * 1L<kva>
let kAddL (k: KPtr) (b: int64<bytes>) : KPtr = k + int64 b * 1L<kva>
let kDiff (a: KPtr) (b: KPtr) : int64<bytes> = int64 (a - b) * 1L<bytes>
let kIsNull (k: KPtr) = k = kptrNull
// lengths (RC.30): int<bytes>; the L forms take int64<bytes> for kernel buffers over 2 GB. kCopy is memmove-safe.
let kCopyL (dst: KPtr) (src: KPtr) (len: int64<bytes>) =
    let d, s, n = int64 dst, int64 src, int64 len
    if d <= s || d >= s + n then
        for i in 0L .. n - 1L do wr8 (d + i) (rd8 (s + i))
    else
        for i in n - 1L .. -1L .. 0L do wr8 (d + i) (rd8 (s + i))
let kZeroL (k: KPtr) (len: int64<bytes>) = for i in 0L .. int64 len - 1L do wr8 (int64 k + i) 0
let kCopy (dst: KPtr) (src: KPtr) (len: int<bytes>) = kCopyL dst src (int64 len * 1L<bytes>)
let kZero (k: KPtr) (len: int<bytes>) = kZeroL k (int64 len * 1L<bytes>)
let kvaOfPaddr (p: PAddr) : KPtr = physToKva (int64 p) * 1L<kva>
let paddrOfKva (k: KPtr) : PAddr = kvaToPhys (int64 k) * 1L<paddr>
let dmaOfPaddr (p: PAddr) : DmaAddr = physToDma (int64 p) * 1L<dma>
let dmaOfKva (k: KPtr) : DmaAddr = dmaOfPaddr (paddrOfKva k)
let dmaOfDevice (v: int64) : DmaAddr = v * 1L<dma>
let dmaAdd (d: DmaAddr) (b: int64<bytes>) : DmaAddr = d + int64 b * 1L<dma>
let dmaLo32 (d: DmaAddr) : int = int (int32 (int64 d))
let dmaHi32 (d: DmaAddr) : int = int (int32 (int64 d >>> 32))

let inline private at (k: KPtr) (off: int<bytes>) = int64 k + int64 off
let kRd8 k off = rd8 (at k off)
let kRd16 k off = rd16 (at k off)
let kRd32 k off = rd32 (at k off)
let kRd64 k off = rd64 (at k off)
let kWr8 k off v = wr8 (at k off) v
let kWr16 k off v = wr16 (at k off) v
let kWr32 k off v = wr32 (at k off) v
let kWr64 k off (v: int64) = wr64 (at k off) v
let kRdPtr k off : KPtr = rd64 (at k off) * 1L<kva>
let kWrPtr k off (p: KPtr) = wr64 (at k off) (int64 p)
let kRdDma k off : DmaAddr = rd64 (at k off) * 1L<dma>
let kWrDma k off (d: DmaAddr) = wr64 (at k off) (int64 d)
let kXchg64 (k: KPtr) (v: int64) = xchg64 (int64 k) v
let kCas64 (k: KPtr) (expected: int64) (v: int64) = cmpxchg64 (int64 k) expected v = expected
type SpinLock = KPtr
let spinLockK (l: SpinLock) = while xchg64 (int64 l) 1L <> 0L do pause ()
let spinUnlockK (l: SpinLock) = wr64 (int64 l) 0L
let spinLockIrq (l: SpinLock) : int64 =
    let f = readFlags ()
    cli ()
    spinLockK l
    f
let spinUnlockIrq (l: SpinLock) (flags: int64) =
    spinUnlockK l
    if flags &&& 0x200L <> 0L then sti ()
