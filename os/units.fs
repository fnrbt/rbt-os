[<AutoOpen>]
module Units

// ============================================================================
// OS layer v1 (track RC): units of measure. Every dimension the OS uses, and
// the ONLY place conversions between them are written. User rule: "use f#
// units": a number with a dimension carries its unit; drivers never multiply
// by 4096/512/1000 themselves, they call a conversion here.
//
// Units are erased at compile time (zero cost) under fsc and rbt. fsc note
// (5c60d58c): arithmetic directly on measured values aborts fsc-compiled code,
// so every conversion strips the unit, computes, and re-tags (x * 1L<u>).
// Interface and rationale: docs/handoff/RC/layer/v1/units.fsi.
// ============================================================================

// ---- sizes ----
[<Measure>] type bytes
[<Measure>] type pages      // 4 KiB pages
[<Measure>] type sectors    // 512-byte logical sectors
[<Measure>] type blk        // a device's logical block (512 or 4096 bytes, per device)
[<Measure>] type px         // pixels
// ---- time ----
[<Measure>] type ns
[<Measure>] type us
[<Measure>] type ms
[<Measure>] type tsc        // CPU timestamp ticks: time.fs and profiling only
[<Measure>] type hz
// ---- hardware positions ----
[<Measure>] type regoff     // byte offset of a register inside a register block
[<Measure>] type ioport     // x86 I/O port number
[<Measure>] type irq        // legacy IRQ line / GSI
[<Measure>] type vector     // IDT vector
[<Measure>] type ip4        // IPv4 address as raw 32 bits (network byte order folded to host by the wire helpers)

// ---- size conversions ----
let pageBytes : int<bytes> = 4096 * 1<bytes>
let sectorBytes : int<bytes> = 512 * 1<bytes>
let pagesToBytes (p: int<pages>) : int64<bytes> = int64 (int p) * 4096L * 1L<bytes>
let bytesToPagesCeil (b: int64<bytes>) : int<pages> = int ((int64 b + 4095L) / 4096L) * 1<pages>
let sectorsToBytes (s: int64<sectors>) : int64<bytes> = int64 s * 512L * 1L<bytes>
let bytesToSectorsCeil (b: int64<bytes>) : int64<sectors> = ((int64 b + 511L) / 512L) * 1L<sectors>
let blkToBytes (n: int64<blk>) (blockBytes: int<bytes/blk>) : int64<bytes> = int64 n * int64 (int blockBytes) * 1L<bytes>
let bytesToBlkCeil (b: int64<bytes>) (blockBytes: int<bytes/blk>) : int64<blk> =
    let bs = int64 (int blockBytes)
    ((int64 b + bs - 1L) / bs) * 1L<blk>
let sectorsToBlk (s: int64<sectors>) (blockBytes: int<bytes/blk>) : int64<blk> =
    (int64 s * 512L / int64 (int blockBytes)) * 1L<blk>
let bytesI64 (b: int<bytes>) : int64<bytes> = int64 (int b) * 1L<bytes>
/// Narrow a byte count to int; panics (failwith) when it does not fit 32 bits.
let bytesI32 (b: int64<bytes>) : int<bytes> =
    let v = int64 b
    if v > 2147483647L || v < -2147483648L then failwith "bytesI32: out of int32 range"
    int v * 1<bytes>

// ---- time conversions ----
let msToUs (m: int64<ms>) : int64<us> = int64 m * 1000L * 1L<us>
let usToMsFloor (u: int64<us>) : int64<ms> = (int64 u / 1000L) * 1L<ms>
let nsToUsCeil (n: int64<ns>) : int64<us> = ((int64 n + 999L) / 1000L) * 1L<us>
let hzPeriodUs (f: int<hz>) : int64<us> = (1000000L / int64 (int f)) * 1L<us>

// ---- 32-bit register / wire words ----
// Defined arithmetically (decimal constants, masks on int64) so fsc (64-bit
// int; a 32-bit register read comes back zero-extended) and int32 (rbt, fsc
// --int32) give the same results. Canonical form of a 32-bit word held in an
// int: its low 32 bits, sign-extended.
/// Low 32 bits of x, sign-extended: the canonical int form of a 32-bit word.
let sx32 (x: int64) : int =
    let lo = x &&& 4294967295L
    if lo >= 2147483648L then int (lo - 4294967296L) else int lo
/// The all-ones 32-bit word in canonical form (-1). Compare register reads with isOnes32, not with =.
let ones32 : int = -1
let isOnes32 (v: int) : bool = sx32 (int64 v) = -1
/// Zero-extend a 32-bit word to int64.
let u32ToI64 (v: int) : int64 = int64 v &&& 4294967295L
/// Logical shift right of a 32-bit word (0..31).
let lsr32 (v: int) (n: int) : int = sx32 (u32ToI64 v >>> n)
/// Unsigned compare of two 32-bit words.
let u32Lt (a: int) (b: int) : bool = u32ToI64 a < u32ToI64 b
/// TCP sequence numbers (RFC 1982 serial arithmetic).
let seqAdd (a: int) (b: int) : int = sx32 (int64 a + int64 b)
let seqDiff (a: int) (b: int) : int = sx32 (int64 a - int64 b)
let seqLt (a: int) (b: int) : bool = seqDiff a b < 0

// ---- IPv4 ----
let ip4Of (a: int) (b: int) (c: int) (d: int) : int<ip4> =
    sx32 ((int64 (a &&& 255) <<< 24) ||| (int64 (b &&& 255) <<< 16) ||| (int64 (c &&& 255) <<< 8) ||| int64 (d &&& 255)) * 1<ip4>
/// Octet i (0 = most significant, as written in a.b.c.d).
let ip4Octet (x: int<ip4>) (i: int) : int = int ((u32ToI64 (int x) >>> (24 - 8 * i)) &&& 255L)
