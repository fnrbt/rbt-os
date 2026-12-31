/// Polled virtio-mmio (version 2) transport with split rings, for freestanding arm64 boot code.
/// Same subset as platform.fs: scalars, loops and direct calls; no heap and no module state.
///
/// `dev` is a register base returned by `find`. Each queue lives in one identity-mapped page owned
/// by the caller, with at most one chain outstanding. From submit until waitUsed succeeds, the
/// device owns the chain and its buffers. After a failed wait it may still write to them: reset
/// the device before reusing that memory.
///
/// Mem.kFlushFence is the only barrier used: on arm64 its mfence is a full-system DMB SY, which
/// orders normal memory and device registers alike.
module ArmVirtio

[<Literal>]
let private Failure = 0xFFFFFFFFFFFFFFFFUL
[<Literal>]
let private Low32 = 0xFFFFFFFFUL
[<Literal>]
let private PageSize = 4096UL
[<Literal>]
let private QueueSize = 8UL

// Registers.
[<Literal>]
let private Magic = 0x000
[<Literal>]
let private Version = 0x004
[<Literal>]
let private DeviceId = 0x008
[<Literal>]
let private DeviceFeatures = 0x010
[<Literal>]
let private DeviceFeaturesSel = 0x014
[<Literal>]
let private DriverFeatures = 0x020
[<Literal>]
let private DriverFeaturesSel = 0x024
[<Literal>]
let private QueueSel = 0x030
[<Literal>]
let private QueueNumMax = 0x034
[<Literal>]
let private QueueNum = 0x038
[<Literal>]
let private QueueReady = 0x044
[<Literal>]
let private QueueNotify = 0x050
[<Literal>]
let private InterruptStatus = 0x060
[<Literal>]
let private InterruptAck = 0x064
[<Literal>]
let private Status = 0x070
[<Literal>]
let private QueueDesc = 0x080
[<Literal>]
let private QueueDriver = 0x090
[<Literal>]
let private QueueDevice = 0x0A0
[<Literal>]
let private ConfigGeneration = 0x0FC
[<Literal>]
let private Config = 0x100

// Device status: ACKNOWLEDGE 1, DRIVER 2, DRIVER_OK 4, FEATURES_OK 8, NEEDS_RESET 0x40, FAILED 0x80.
[<Literal>]
let private Negotiated = 11UL
[<Literal>]
let private Running = 15UL

// Queue page: descriptors at 0, then the rings, then driver-private 64-bit words that the device
// is never told about.
[<Literal>]
let private Avail = 0x80UL
[<Literal>]
let private Used = 0x100UL
[<Literal>]
let private State = 0x800UL
[<Literal>]
let private OwnerDev = 0x808UL
[<Literal>]
let private OwnerQueue = 0x810UL
/// Number of completed chains, modulo 2^16: the next index in both rings.
[<Literal>]
let private Index = 0x818UL
[<Literal>]
let private Head = 0x820UL
/// Device-writable bytes in the outstanding chain.
[<Literal>]
let private Writable = 0x828UL

// State values. A broken queue stays unusable until reset, negotiate and setup.
[<Literal>]
let private Idle = 0x5642515F49444C45UL
[<Literal>]
let private Pending = 0x5642515F50454E44UL
[<Literal>]
let private Broken = 0x5642515F4641494CUL

// ---- access -----------------------------------------------------------------

let private reg (dev: uint64) (offset: int) : uint64 =
    uint64 (mmioRd32 (mmioOf (int64 dev)) offset) &&& Low32

let private setReg (dev: uint64) (offset: int) (value: uint64) : unit =
    mmioWr32 (mmioOf (int64 dev)) offset (int value)

/// A device address in a low/high register pair.
let private setRegDma (dev: uint64) (offset: int) (addr: uint64) : unit =
    let dma = dmaOfKva (kptrOf (int64 addr))
    mmioWr32 (mmioOf (int64 dev)) offset (dmaLo32 dma)
    mmioWr32 (mmioOf (int64 dev)) (offset + 4) (dmaHi32 dma)

let private rd16 (at: uint64) : uint64 =
    uint64 (kRd16 (kptrOf (int64 at)) 0<bytes>) &&& 0xFFFFUL

let private rd32 (at: uint64) : uint64 =
    uint64 (kRd32 (kptrOf (int64 at)) 0<bytes>) &&& Low32

let private rd64 (at: uint64) : uint64 =
    uint64 (kRd64 (kptrOf (int64 at)) 0<bytes>)

let private wr16 (at: uint64) (value: uint64) : unit =
    kWr16 (kptrOf (int64 at)) 0<bytes> (int value)

let private wr64 (at: uint64) (value: uint64) : unit =
    kWr64 (kptrOf (int64 at)) 0<bytes> (int64 value)

// ---- device -----------------------------------------------------------------

/// Register base of the first device of this type, in device tree order; 0UL if there is none.
let find (dtb: uint64) (bound: uint64) (deviceId: uint64) : uint64 =
    let mutable found = 0UL
    if deviceId <> 0UL then
        let count = ArmPlatform.virtioCount dtb bound
        let mutable i = 0UL
        while found = 0UL && i < count do
            let dev = ArmPlatform.virtioBase dtb bound i
            // ArmPlatform has validated 0x100 bytes at a nonzero base, enough for these registers.
            // The size costs another device tree scan, so only a match pays for it.
            if dev <> 0UL && (dev &&& 3UL) = 0UL
               && reg dev Magic = 0x74726976UL // "virt"
               && reg dev Version = 2UL
               && reg dev DeviceId = deviceId then
                let size = ArmPlatform.virtioSize dtb bound i
                // The config area needs the window to reach 0x200.
                if size >= 0x200UL && dev <= 0xFFFFFFFFFFFFFFFFUL - size then found <- dev
            i <- i + 1UL
    found

/// Tell the device that the driver gave up. It may still own submitted buffers until reset.
let fail (dev: uint64) : unit =
    setReg dev Status (reg dev Status ||| 0x80UL)

/// True once the device reports that the reset is complete, so it no longer uses any queue.
let reset (dev: uint64) : bool =
    if dev = 0UL then false
    else
        Mem.kFlushFence ()
        setReg dev Status 0UL
        let mutable spins = 1000000UL
        while spins > 0UL && reg dev Status <> 0UL do
            spins <- spins - 1UL
        Mem.kFlushFence ()
        spins > 0UL

/// Write a status value and check that the device kept exactly that.
let private advance (dev: uint64) (status: uint64) : bool =
    setReg dev Status status
    reg dev Status = status

/// Feature bits 0..31 offered by the device, whether or not they were accepted.
let offeredLow (dev: uint64) : uint64 =
    setReg dev DeviceFeaturesSel 0UL
    reg dev DeviceFeatures

let private offeredHigh (dev: uint64) : uint64 =
    setReg dev DeviceFeaturesSel 1UL
    reg dev DeviceFeatures

/// Reset, then accept exactly `requiredLow` and VERSION_1 (bit 32). Bits 24..31 change the ring
/// format or are reserved, and are not supported here.
let negotiate (dev: uint64) (requiredLow: uint64) : bool =
    if requiredLow > 0xFFFFFFUL || not (reset dev) then false
    else
        let mutable ok = advance dev 1UL && advance dev 3UL
        if ok then
            ok <- (offeredLow dev &&& requiredLow) = requiredLow && (offeredHigh dev &&& 1UL) = 1UL
        if ok then
            setReg dev DriverFeaturesSel 0UL
            setReg dev DriverFeatures requiredLow
            setReg dev DriverFeaturesSel 1UL
            setReg dev DriverFeatures 1UL
            ok <- advance dev Negotiated
        if not ok then fail dev
        ok

/// Call after every queue is set up.
let start (dev: uint64) : bool =
    if reg dev Status <> Negotiated then false
    else
        Mem.kFlushFence ()
        advance dev Running

/// A 32-bit device configuration field, zero-extended. An offset that is unaligned or outside the
/// 0x100 bytes checked by `find` gives 0xFFFFFFFFFFFFFFFFUL.
let config32 (dev: uint64) (offset: uint64) : uint64 =
    if offset > 0xFCUL || (offset &&& 3UL) <> 0UL then Failure
    else reg dev (Config + int offset)

/// Equal values before and after reading several fields mean that they are consistent.
let generation (dev: uint64) : uint64 = reg dev ConfigGeneration

// ---- queue ------------------------------------------------------------------

let private pageValid (page: uint64) : bool =
    page <> 0UL && (page &&& (PageSize - 1UL)) = 0UL && page <= 0xFFFFFFFFFFFFFFFFUL - PageSize

/// Give the device one queue of 8 entries. Needs a negotiated device that is not started yet.
let setup (dev: uint64) (queueIndex: uint64) (page: uint64) : bool =
    if not (pageValid page) || queueIndex > 0xFFFFUL || reg dev Status <> Negotiated then false
    else
        setReg dev QueueSel queueIndex
        if reg dev QueueReady <> 0UL || reg dev QueueNumMax < QueueSize then false
        else
            let mutable i = 0UL
            while i < PageSize do
                wr64 (page + i) 0UL
                i <- i + 8UL
            wr16 (page + Avail) 1UL // NO_INTERRUPT
            wr64 (page + OwnerDev) dev
            wr64 (page + OwnerQueue) queueIndex
            setReg dev QueueNum QueueSize
            setRegDma dev QueueDesc page
            setRegDma dev QueueDriver (page + Avail)
            setRegDma dev QueueDevice (page + Used)
            Mem.kFlushFence ()
            setReg dev QueueReady 1UL
            let ok = reg dev QueueReady = 1UL && reg dev Status = Negotiated
            wr64 (page + State) (if ok then Idle else Broken)
            ok

/// Flags: 1 NEXT, 2 WRITE (the device writes). A buffer must not wrap or touch the queue page.
/// `page` and `addr` must be in the same address space: both KVA or both DMA.
let private descValid (page: uint64) (addr: uint64) (len: uint64) (flags: uint64) (next: uint64) : bool =
    addr <> 0UL
    && len <> 0UL
    && len <= Low32
    && addr <= 0xFFFFFFFFFFFFFFFFUL - len
    && (addr + len <= page || addr >= page + PageSize)
    && flags <= 3UL
    && next < QueueSize

/// Fill one descriptor of an idle queue. `next` must be below 8 even without NEXT.
let desc (page: uint64) (slot: uint64) (addr: uint64) (len: uint64) (flags: uint64) (next: uint64) : bool =
    if not (pageValid page) || slot >= QueueSize then false
    elif rd64 (page + State) <> Idle || not (descValid page addr len flags next) then false
    elif (flags &&& 1UL) <> 0UL && next = slot then false
    else
        // `int len` keeps the low 32 bits; the device reads them as unsigned.
        vqWriteDesc (kptrOf (int64 page)) (int slot) (dmaOfKva (kptrOf (int64 addr)))
            (int len * 1<bytes>) (int flags) (int next)
        true

/// Device-writable bytes in the chain; Failure if a descriptor is invalid, a readable one follows a
/// writable one, the total exceeds 32 bits, or there are more than 8 links (a cycle).
let private chainWritable (page: uint64) (head: uint64) : uint64 =
    let pageDma = uint64 (dmaRaw (dmaOfKva (kptrOf (int64 page)))) // descriptors hold DMA addresses
    let mutable slot = head
    let mutable left = QueueSize
    let mutable total = 0UL
    let mutable writable = 0UL
    let mutable ok = true
    let mutable go = true
    while ok && go do
        let at = uint64 (kAdd (kptrOf (int64 page)) (vqDescOff (int slot)))
        let len = rd32 (at + 8UL)
        let flags = rd16 (at + 12UL)
        let next = rd16 (at + 14UL)
        if left = 0UL || not (descValid pageDma (rd64 at) len flags next) then ok <- false
        elif (flags &&& 2UL) = 0UL && writable <> 0UL then ok <- false
        else
            total <- total + len
            if (flags &&& 2UL) <> 0UL then writable <- writable + len
            if total > Low32 then ok <- false
            left <- left - 1UL
            slot <- next
            go <- (flags &&& 1UL) <> 0UL
    if ok then writable else Failure

/// Publish the chain at `head` and notify the device. False means that nothing was published.
let submit (dev: uint64) (queueIndex: uint64) (page: uint64) (head: uint64) : bool =
    if not (pageValid page) || head >= QueueSize then false
    elif rd64 (page + State) <> Idle then false
    elif rd64 (page + OwnerDev) <> dev || rd64 (page + OwnerQueue) <> queueIndex then false
    elif reg dev Status <> Running then false
    else
        let index = rd64 (page + Index)
        let writable = chainWritable page head
        if writable = Failure then false
        elif rd16 (page + Used + 2UL) <> index then
            // A completion that nobody asked for.
            wr64 (page + State) Broken
            false
        else
            wr64 (page + Head) head
            wr64 (page + Writable) writable
            wr64 (page + State) Pending
            kWr16 (kptrOf (int64 (page + Avail))) (vqAvailOff (int (index &&& 7UL))) (int head)
            Mem.kFlushFence () // descriptors, buffers and ring entry before the index
            wr16 (page + Avail + 2UL) ((index + 1UL) &&& 0xFFFFUL)
            Mem.kFlushFence () // index before the notification
            setReg dev QueueNotify queueIndex
            true

/// Wait for the outstanding chain and return the byte count reported by the device, which must be
/// in [minLen, maxLen] and fit the chain's writable buffers. 0xFFFFFFFFFFFFFFFFUL on failure: after
/// a timeout the chain is still outstanding and may be waited for again; a bad completion or
/// device status breaks the queue.
let waitUsed (dev: uint64) (page: uint64) (head: uint64) (minLen: uint64) (maxLen: uint64) : uint64 =
    if not (pageValid page) || minLen > maxLen then Failure
    elif rd64 (page + State) <> Pending then Failure
    elif rd64 (page + OwnerDev) <> dev || rd64 (page + Head) <> head then Failure
    else
        let index = rd64 (page + Index)
        let expected = (index + 1UL) &&& 0xFFFFUL
        // Status reads are slow MMIO (they exit to the hypervisor), so poll the used index in memory
        // and look for a failed device only every 256 polls, and once more after the loop.
        let mutable spins = 10000000UL
        let mutable running = reg dev Status = Running
        let mutable seen = rd16 (page + Used + 2UL)
        while running && seen = index && spins > 0UL do
            spins <- spins - 1UL
            if (spins &&& 255UL) = 0UL then running <- reg dev Status = Running
            seen <- rd16 (page + Used + 2UL)
        Mem.kFlushFence () // index before the status, the ring entry and the buffers
        running <- running && reg dev Status = Running
        if running && seen = index then Failure
        else
            let irq = reg dev InterruptStatus &&& 3UL
            if irq <> 0UL then setReg dev InterruptAck irq
            if not running || seen <> expected then
                wr64 (page + State) Broken
                Failure
            else
                let entry = uint64 (kAdd (kptrOf (int64 (page + Used))) (vqUsedElemOff (int (index &&& 7UL))))
                let id = rd32 entry
                let len = rd32 (entry + 4UL)
                if id = head && len >= minLen && len <= maxLen && len <= rd64 (page + Writable) then
                    wr64 (page + Index) expected
                    wr64 (page + State) Idle
                    len
                else
                    wr64 (page + State) Broken
                    Failure
