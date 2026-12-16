// STAND-IN for os/units.fs, from layer/v1/units.fsi
[<AutoOpen>]
module Units
[<Measure>] type bytes
[<Measure>] type pages
[<Measure>] type sectors
[<Measure>] type blk
[<Measure>] type px
[<Measure>] type ns
[<Measure>] type us
[<Measure>] type ms
[<Measure>] type tsc
[<Measure>] type hz
[<Measure>] type regoff
[<Measure>] type ioport
[<Measure>] type irq
[<Measure>] type vector
[<Measure>] type gpuva

let pageBytes : int<bytes> = 4096<bytes>
let sectorBytes : int<bytes> = 512<bytes>
let pagesToBytes (p: int<pages>) : int64<bytes> = int64 p * 4096L<bytes>
let bytesToPagesCeil (b: int64<bytes>) : int<pages> = int ((int64 b + 4095L) / 4096L) * 1<pages>
let sectorsToBytes (s: int64<sectors>) : int64<bytes> = int64 s * 512L<bytes>
let bytesToSectorsCeil (b: int64<bytes>) : int64<sectors> = ((int64 b + 511L) / 512L) * 1L<sectors>
let msToUs (m: int64<ms>) : int64<us> = int64 m * 1000L<us>
let usToMsFloor (u: int64<us>) : int64<ms> = (int64 u / 1000L) * 1L<ms>
let nsToUsCeil (n: int64<ns>) : int64<us> = ((int64 n + 999L) / 1000L) * 1L<us>
let hzPeriodUs (h: int<hz>) : int64<us> = (1_000_000L / int64 h) * 1L<us>
let blkToBytes (b: int64<blk>) (size: int<bytes/blk>) : int64<bytes> = int64 b * int64 size * 1L<bytes>
let bytesToBlkCeil (b: int64<bytes>) (size: int<bytes/blk>) : int64<blk> =
    ((int64 b + int64 size - 1L) / int64 size) * 1L<blk>
let sectorsToBlk (s: int64<sectors>) (size: int<bytes/blk>) : int64<blk> = (int64 s * 512L / int64 size) * 1L<blk>
let bytesI64 (b: int<bytes>) : int64<bytes> = int64 b * 1L<bytes>
let bytesI32 (b: int64<bytes>) : int<bytes> =
    if int64 b > int64 System.Int32.MaxValue || int64 b < int64 System.Int32.MinValue then failwithf "bytesI32: %d out of range" (int64 b)
    int b * 1<bytes>

let sx32 (v: int64) : int = int (int32 v)
let ones32 : int = -1
let lsr32 (w: int) (n: int) : int = int (uint32 w >>> n)
let u32ToI64 (w: int) : int64 = int64 (uint32 w)
/// The all-ones 32-bit word in canonical form (-1).
let isOnes32 (v: int) : bool = sx32 (int64 v) = -1
let u32Lt (a: int) (b: int) : bool = uint32 a < uint32 b
let seqAdd (a: int) (b: int) : int = sx32 (int64 a + int64 b)
let seqDiff (a: int) (b: int) : int = sx32 (int64 a - int64 b)
let seqLt (a: int) (b: int) : bool = seqDiff a b < 0
[<Measure>] type ip4
let ip4Of (a: int) (b: int) (c: int) (d: int) : int<ip4> = sx32 ((int64 a <<< 24) ||| (int64 b <<< 16) ||| (int64 c <<< 8) ||| int64 d) * 1<ip4>
let ip4Octet (ip: int<ip4>) (i: int) : int = (int ip >>> (24 - 8 * i)) &&& 0xFF
type GpuVa = int64<gpuva>
let gvaOf (v: int64) : GpuVa = v * 1L<gpuva>
let gvaAdd (g: GpuVa) (b: int64<bytes>) : GpuVa = g + int64 b * 1L<gpuva>
let gvaLo32 (g: GpuVa) : int = sx32 (int64 g)
let gvaHi32 (g: GpuVa) : int = sx32 (int64 g >>> 32)
