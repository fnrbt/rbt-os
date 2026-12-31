/// Single-owner, polled virtio-blk reader and the boot check for scripts/arm64_blk.py.
/// Same subset as virtio.fs: scalars, loops and direct calls; no heap and no module state.
///
/// Nothing is written unless the boot arguments carry the fixture token and sector 3 of the disk
/// holds exactly the pattern derived from it. The only sector ever written is sector 7.
module ArmIo

[<Literal>]
let private DtbLimit = 0x200000UL

// Fixture layout, shared with scripts/arm64_blk.py.
[<Literal>]
let private Sectors = 2048UL
[<Literal>]
let private SeedSector = 3UL
[<Literal>]
let private WriteSector = 7UL
[<Literal>]
let private SeedTag = 0x5345454400000000UL // "SEED"
[<Literal>]
let private WriteTag = 0x5752495400000000UL // "WRIT"

// virtio-blk device type, feature bits and request types.
[<Literal>]
let private BlockDevice = 2UL
[<Literal>]
let private FeatureReadOnly = 0x20UL
[<Literal>]
let private FeatureFlush = 0x200UL
[<Literal>]
let private Read = 0UL
[<Literal>]
let private Write = 1UL
[<Literal>]
let private Flush = 4UL

// Scratch layout: the queue page, then the request page.
[<Literal>]
let private ScratchSize = 0x2000UL
[<Literal>]
let private Header = 0x1000UL
[<Literal>]
let private Status = 0x1040UL
[<Literal>]
let private Owner = 0x1080UL
[<Literal>]
let private Capacity = 0x1088UL
[<Literal>]
let private Generation = 0x1090UL
[<Literal>]
let private Data = 0x1200UL
[<Literal>]
let private SectorSize = 512UL

let private rd64 (at: uint64) : uint64 =
    uint64 (Addr.kRd64 (Addr.kptrOf (int64 at)) 0<bytes>)

let private wr64 (at: uint64) (value: uint64) : unit =
    Addr.kWr64 (Addr.kptrOf (int64 at)) 0<bytes> (int64 value)

// ---- sector buffer ------------------------------------------------------------

let private clear (scratch: uint64) : unit =
    let mutable i = 0UL
    while i < SectorSize do
        wr64 (scratch + Data + i) 0UL
        i <- i + 8UL

/// Word i of a fixture sector is nonce ^ (tag + i), little-endian.
let private fill (scratch: uint64) (nonce: uint64) (tag: uint64) : unit =
    let mutable i = 0UL
    while i < 64UL do
        wr64 (scratch + Data + (i <<< 3)) (nonce ^^^ (tag + i))
        i <- i + 1UL

let private matches (scratch: uint64) (nonce: uint64) (tag: uint64) : bool =
    let mutable i = 0UL
    while i < 64UL && rd64 (scratch + Data + (i <<< 3)) = (nonce ^^^ (tag + i)) do
        i <- i + 1UL
    i = 64UL

// ---- device -------------------------------------------------------------------

let private valid (dev: uint64) (scratch: uint64) : bool =
    dev <> 0UL && scratch <> 0UL && (scratch &&& 0xFFFUL) = 0UL
    && scratch <= 0xFFFFFFFFFFFFFFFFUL - ScratchSize

/// Capacity in 512-byte sectors. Bind the queue to one coherent configuration; a later generation
/// change requires a new session, even if the capacity happens to be the same.
let private geometry (dev: uint64) (scratch: uint64) : uint64 =
    let mutable tries = 16
    let mutable capacity = 0UL
    while tries > 0 do
        let before = ArmVirtio.generation dev
        let low = ArmVirtio.config32 dev 0UL
        let high = ArmVirtio.config32 dev 4UL
        if ArmVirtio.generation dev = before then
            wr64 (scratch + Generation) before
            capacity <- low ||| (high <<< 32)
            tries <- 0
        else tries <- tries - 1
    capacity

/// The private words are outside all DMA buffers. Capacity is zero while an operation is in flight
/// or the device may still own the request after a failed completion. Never reuse those buffers
/// until the device has acknowledged reset.
let private start (dev: uint64) (scratch: uint64) (writable: bool) : uint64 =
    if not (valid dev scratch) then 0UL
    else
        wr64 (scratch + Owner) dev
        wr64 (scratch + Capacity) 0UL
        let features = if writable then FeatureFlush else 0UL
        if ArmVirtio.negotiate dev features
           && (not writable || (ArmVirtio.offeredLow dev &&& FeatureReadOnly) = 0UL)
           && ArmVirtio.setup dev 0UL scratch && ArmVirtio.start dev then
            let capacity = geometry dev scratch
            wr64 (scratch + Capacity) capacity
            capacity
        else 0UL

/// Begin reading one discovered block device using two exclusive, aligned pages. Returns the number
/// of sectors, zero on failure. Call stop even on failure; only a successful stop releases the pages.
let openReader (dev: uint64) (scratch: uint64) : uint64 = start dev scratch false

let stop (dev: uint64) (scratch: uint64) : bool =
    if not (valid dev scratch) || rd64 (scratch + Owner) <> dev then false
    else
        wr64 (scratch + Capacity) 0UL
        if not (ArmVirtio.reset dev) then false
        else
            wr64 (scratch + Owner) 0UL
            true

/// Run one request to completion. Flush has no data. Only the fixture below issues writes.
let private request (dev: uint64) (scratch: uint64) (kind: uint64) (sector: uint64) : bool =
    let capacity = rd64 (scratch + Capacity)
    let transfer = kind <> Flush
    if sector >= capacity then false
    else
        wr64 (scratch + Capacity) 0UL
        let generation = rd64 (scratch + Generation)
        if kind = Read then clear scratch
        wr64 (scratch + Header) kind // le32 type, then le32 reserved = 0
        wr64 (scratch + Header + 8UL) sector
        wr64 (scratch + Status) 0xFFFFFFFFFFFFFFFFUL
        // Descriptor flags: 1 NEXT, 2 WRITE (the device writes).
        let ready =
            ArmVirtio.desc scratch 0UL (scratch + Header) 16UL 1UL (if transfer then 1UL else 2UL)
            && (not transfer
                || ArmVirtio.desc scratch 1UL (scratch + Data) SectorSize (if kind = Read then 3UL else 1UL) 2UL)
            && ArmVirtio.desc scratch 2UL (scratch + Status) 1UL 2UL 0UL
        let used = if kind = Read then SectorSize + 1UL else 1UL
        let ok =
            ready
            && ArmVirtio.generation dev = generation
            && ArmVirtio.submit dev 0UL scratch 0UL
            && ArmVirtio.waitUsed dev scratch 0UL used used = used
            // Status byte 0 (OK), and the bytes after it untouched.
            && rd64 (scratch + Status) = 0xFFFFFFFFFFFFFF00UL
            && ArmVirtio.generation dev = generation
        if ok then wr64 (scratch + Capacity) capacity
        else ArmVirtio.fail dev
        ok

/// Borrow one sector until the next request or stop. A bad LBA is refused without consuming the
/// queue; a device failure closes it to further requests until stop and a fresh open.
let readSector (dev: uint64) (scratch: uint64) (sector: uint64) : KPtr =
    if valid dev scratch && rd64 (scratch + Owner) = dev && request dev scratch Read sector then
        kptrOf (int64 (scratch + Data))
    else kptrOf 0L

// ---- explicitly bound disposable fixture --------------------------------------

let private verify (dev: uint64) (scratch: uint64) (sector: uint64) (nonce: uint64) (tag: uint64) : bool =
    readSector dev scratch sector <> kptrOf 0L && matches scratch nonce tag

/// The write is authorized for exactly the seeded image. Recheck both halves of capacity even if
/// the device did not signal a configuration change.
let private sameFixture (dev: uint64) (scratch: uint64) : bool =
    let generation = rd64 (scratch + Generation)
    ArmVirtio.generation dev = generation
    && ArmVirtio.config32 dev 0UL = Sectors
    && ArmVirtio.config32 dev 4UL = 0UL
    && ArmVirtio.generation dev = generation

let private exercise (dev: uint64) (scratch: uint64) (nonce: uint64) : bool =
    if start dev scratch true <> Sectors || not (verify dev scratch SeedSector nonce SeedTag) then false
    else
        fill scratch nonce WriteTag
        sameFixture dev scratch
        && request dev scratch Write WriteSector
        && request dev scratch Flush 0UL
        && verify dev scratch WriteSector nonce WriteTag
        && sameFixture dev scratch

/// Reset between the writer and an independent read-only session. Do not credit an old completion,
/// the writer's data buffer or the writer's cached configuration as proof of the second read.
let internal fixture (dev: uint64) (scratch: uint64) (nonce: uint64) : bool =
    if nonce = 0UL || not (valid dev scratch) then false
    else
        let written = exercise dev scratch nonce
        if not (stop dev scratch) || not written then false
        else
            let verified =
                openReader dev scratch = Sectors
                && verify dev scratch SeedSector nonce SeedTag
                && verify dev scratch WriteSector nonce WriteTag
                && sameFixture dev scratch
            stop dev scratch && verified

/// The sector written (7) after flush, readback and reset; 0UL otherwise.
[<NoAllocSysV("arm_block")>]
let block (dtb: uint64) (scratch: uint64) : uint64 =
    let nonce = ArmPlatform.blkFixture dtb DtbLimit
    if nonce = 0UL then 0UL
    else
        let dev = ArmVirtio.find dtb DtbLimit BlockDevice
        if fixture dev scratch nonce then WriteSector else 0UL
