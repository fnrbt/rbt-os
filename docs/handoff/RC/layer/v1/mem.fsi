// v1 DECISION (main, 2026-12-16): every layer signature uses int<bytes> (int64<bytes>, int<pages>, int<sectors>);
// plain int only inside layer bodies. Implemented for addr.fs by RC.22 (flag day; scripts/retype_offsets.py).
/// mem.fs: bulk memory operations, byte order, static kernel blocks and typed overlays. Hot loops live here
/// (kRaw once per run, `// RC-HOT`), unit-tested in the host build; drivers never write their own byte loops.
[<AutoOpen>]
module Mem
// kCopy/kZero (int<bytes>) live in addr.fs; kCopy is memmove-safe (RC.30). Kernel buffers over 2 GB:
val kCopyL : dst: KPtr -> src: KPtr -> len: int64<bytes> -> unit
val kZeroL : KPtr -> int64<bytes> -> unit
val kFill32 : KPtr -> count: int -> value: int -> unit
/// Strided 2-D copy (X-tile: dst 4096/src 512; Y-tile: 512/16, both directions). rowBytes any multiple of 4,
/// 4-byte alignment only; strides int<bytes>. (J2)
val kCopyRows : dst: KPtr -> dstStride: int<bytes> -> src: KPtr -> srcStride: int<bytes> -> rowBytes: int<bytes> -> rows: int -> unit
/// clflushopt (CPUID.7 EBX bit 23) else clflush over every line of [k, k+len); NO fence: callers flush many spans
/// and then call kFlushFence once (J2)
val kFlushRange : KPtr -> int<bytes> -> unit
val kFlushFence : unit -> unit
val kSum64 : KPtr -> int<bytes> -> int64              // sum of 64-bit words (J2 firmware self-check)
val kEq : KPtr -> KPtr -> int<bytes> -> bool
// Byte order at KPtr + off (N2: wire formats; V: on-disk BE fields)
val be16 : KPtr -> int<bytes> -> int
val be32 : KPtr -> int<bytes> -> int
val be64 : KPtr -> int<bytes> -> int64
val setBe16 : KPtr -> int<bytes> -> int -> unit
val setBe32 : KPtr -> int<bytes> -> int -> unit
val setBe64 : KPtr -> int<bytes> -> int64 -> unit
// (little-endian = kRd16/kRd32/kRd64 in addr.fs)
/// Internet checksum (one's complement) over a byte range (N2)
val inetSum : KPtr -> int<bytes> -> int -> int
/// CRC32 (IEEE, reflected) and CRC32C over a byte range (V: GPT, jfs)
// Standard convention: crc32 = finish (update init) with init = ones32 and final xor ones32. Incremental: (V)
val crc32 : KPtr -> int<bytes> -> int
val crc32Init : int
val crc32Update : crc: int -> KPtr -> int<bytes> -> int
val crc32Finish : int -> int
val crc32c : KPtr -> int<bytes> -> int
val crc32cUpdate : crc: int -> KPtr -> int<bytes> -> int
// Static kernel blocks: the ONE way to hold module-level shared mutable state that is not a scalar (RC.md 9.3).
// Callable before page init (console locks, log ring); bump-allocated from a reserved static region (image .bss
// emitted like __rbt_statics, size fixed at link); never freed; idempotent per name (same name = same block). (RB2)
val kStaticBlock : name: string -> size: int<bytes> -> KPtr     // (T, J2, Z/RB2)
// Typed overlays: [<Struct; RawOverlay>] records viewed at a KPtr (the record type IS the layout). KPtr/DmaAddr
// fields are allowed and preferred over int64 (E). Arrays of records: overlayAt with an index.
val overlay<'T> : KPtr -> 'T
val overlayAt<'T> : KPtr -> index: int -> 'T   // (waits for fsc overlaySizeOf, K)           // k + index * overlaySizeOf<'T> (no tail padding; padded arrays use overlayStride)
val overlayStride<'T> : KPtr -> stride: int<bytes> -> index: int -> 'T   // on-disk/variable strides (GPT) (V)
val overlaySize<'T> : int<bytes>
