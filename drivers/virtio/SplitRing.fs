/// Virtio split ring wire layout, shared by the PCI and MMIO transports. Stateless; ring placement,
/// alignment, barriers and queue policy belong to each transport.
[<AutoOpen>]
module SplitRing

// Descriptor: 16 bytes each: addr(8) + len(4) + flags(2) + next(2)
// Available ring: flags(2) + idx(2) + ring[size](2 each) + used_event(2)
// Used ring: flags(2) + idx(2) + ring[size](elem=id(4)+len(4)) + avail_event(2)

let vqDescOff (idx: int) = idx * 16<bytes>
let vqDescNextOff (idx: int) = (idx * 16 + 14) * 1<bytes>
let vqAvailOff (idx: int) = (4 + idx * 2) * 1<bytes>
let vqUsedElemOff (idx: int) = (4 + idx * 8) * 1<bytes>

// One 16-byte descriptor in table `tbl`. `len` is stored as its low 32 bits, unsigned on the wire.
let vqWriteDesc (tbl: KPtr) (idx: int) (a: DmaAddr) (len: int<bytes>) (flags: int) (next: int) =
    let d = kAdd tbl (vqDescOff idx)
    kWrDma d 0<bytes> a
    kWr32 d 8<bytes> (int len)
    kWr16 d 12<bytes> flags
    kWr16 d 14<bytes> next
