/// Host build: what generated overlay classes (tools/hostbuild/gen) compile to. Public because the generated
/// classes live in the driver assembly; it is host-build plumbing, not OS API: only generated files use it
/// (tools/hostbuild/build.sh rejects any other use).
namespace HostLayer

module OverlayAccess =
    let private zx (width: int) (v: int64) =
        match width with
        | 1 -> v &&& 0xFFL
        | 2 -> v &&& 0xFFFFL
        | 4 -> v &&& 0xFFFFFFFFL
        | _ -> v
    /// The field at `address + offset`, `width` bytes, zero-extended (the field's type converts it).
    let read (address: int64) (offset: int) (width: int) : int64 = zx width (HostMem.read (address + int64 offset) width)
    let write (address: int64) (offset: int) (width: int) (value: int64) = HostMem.write (address + int64 offset) width (zx width value)
    let private mask (bitWidth: int) = if bitWidth = 32 then 0xFFFFFFFFL else (1L <<< bitWidth) - 1L
    /// A [<Bits N>] field: N bits at `bitOffset` of the 32-bit container at `address + offset`.
    let readBits (address: int64) (offset: int) (bitOffset: int) (bitWidth: int) : int64 =
        (read address offset 4 >>> bitOffset) &&& mask bitWidth
    /// Read-modify-write of the container: the other bits are kept.
    let writeBits (address: int64) (offset: int) (bitOffset: int) (bitWidth: int) (value: int64) =
        let m = mask bitWidth <<< bitOffset
        let old = read address offset 4
        write address offset 4 ((old &&& ~~~m) ||| ((value <<< bitOffset) &&& m))
