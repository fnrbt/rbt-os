/// units.fs: every dimension the OS uses, and the ONLY place conversions between them are written.
/// Units are erased at compile time (zero cost) and work under fsc and rbt. Drivers never multiply by
/// 4096/512/1000 themselves: they call a conversion here. Raw unitless `int` in driver code should be rare.
[<AutoOpen>]
module Units

// ---- sizes ----
[<Measure>] type bytes
[<Measure>] type pages      // 4 KiB pages
[<Measure>] type sectors    // 512-byte logical sectors (devices with 4Kn sectors convert through bytes)
[<Measure>] type blk        // device logical block (512 or 4096 per device) (V)
[<Measure>] type px         // pixels (widths, heights, x/y)
// ---- time ----
[<Measure>] type ns
[<Measure>] type us
[<Measure>] type ms
[<Measure>] type tsc        // CPU timestamp ticks: only time.fs and profiling code see this
[<Measure>] type hz
// ---- hardware positions ----
[<Measure>] type regoff     // byte offset of a register inside a register block
[<Measure>] type ioport     // x86 I/O port number
[<Measure>] type irq        // legacy IRQ line / GSI
[<Measure>] type vector     // IDT vector
[<Measure>] type gpuva      // GPU virtual address (GGTT up to 4 GiB, PPGTT up to 48 bits)  (J3)

val pageBytes : int<bytes>                              // 4096 (pageSize is page.fs's legacy int)
val sectorBytes : int<bytes>                            // 512
val pagesToBytes : int<pages> -> int64<bytes>
val bytesToPagesCeil : int64<bytes> -> int<pages>
val sectorsToBytes : int64<sectors> -> int64<bytes>
val bytesToSectorsCeil : int64<bytes> -> int64<sectors>
val msToUs : int64<ms> -> int64<us>
val usToMsFloor : int64<us> -> int64<ms>
val nsToUsCeil : int64<ns> -> int64<us>
val hzPeriodUs : int<hz> -> int64<us>
val blkToBytes : int64<blk> -> int<bytes/blk> -> int64<bytes>
val bytesToBlkCeil : int64<bytes> -> int<bytes/blk> -> int64<blk>
val sectorsToBlk : int64<sectors> -> int<bytes/blk> -> int64<blk>
val bytesI64 : int<bytes> -> int64<bytes>               // widen without losing the unit
val bytesI32 : int64<bytes> -> int<bytes>               // narrow; panics if out of int32 range

// ---- 32-bit wire / register words, defined arithmetically so fsc (64-bit int) and int32 agree (N2, V) ----
/// Low 32 bits, sign-extended. Canonical form of every 32-bit register/wire value held in an `int`.
val sx32 : int64 -> int
val ones32 : int                                        // 0xFFFFFFFF as a 32-bit word (= -1)
val lsr32 : int -> int -> int                           // logical shift right of a 32-bit word
val u32ToI64 : int -> int64                             // zero-extend
val u32Lt : int -> int -> bool                          // unsigned compare
// TCP sequence arithmetic (RFC 1982 serial numbers)
val seqAdd : int -> int -> int
val seqDiff : int -> int -> int                         // sx32 (a - b)
val seqLt : int -> int -> bool
// IPv4 addresses (raw 32-bit, network order kept by the wire helpers in mem.fs)
[<Measure>] type ip4
val ip4Of : int -> int -> int -> int -> int<ip4>
val ip4Octet : int<ip4> -> int -> int
// GPU VA helpers (moved from gt_intel.fs; shared Intel/AMD)
type GpuVa = int64<gpuva>
val gvaOf : int64 -> GpuVa
val gvaAdd : GpuVa -> int64<bytes> -> GpuVa
val gvaLo32 : GpuVa -> int
val gvaHi32 : GpuVa -> int
