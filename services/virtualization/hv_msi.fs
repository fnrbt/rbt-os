[<AutoOpen>]
module HvMsi

// VMM-owned PCI interrupt functions. Configuration and masked edges belong
// to the function; an emitted edge waiting for ring space already has an
// APIC destination and must not be rerouted by later table writes.
let private VmMsi = 0x10000
let private SlotCount = 10
let private SlotBytes = 0x380
let private DirtySlots = 0x13C00<bytes>
let private EntryCount = 32
let private Table = 0x20<bytes>
let private Pending = 0x14<bytes>
let private DirtyCpus = 0x220<bytes>
let private Routes = 0x230<bytes> // eight per-destination 256-bit APIC IRR bitmaps
let private TableBar = 0x8000
let private PbaBar = 0x9000

let private slotPtr (vm: KPtr) (slot: int) = kAdd vm ((VmMsi + slot * SlotBytes) * 1<bytes>)
let private slotValid (slot: int) = slot >= 0 && slot < SlotCount
let private count (s: KPtr) = kRd8 s 1<bytes>
let private ctrl (s: KPtr) = kRd16 s 2<bytes>
let private tableEntry (s: KPtr) (index: int) = kAdd s (Table + index * 16<bytes>)
let private routeBits (s: KPtr) (cpu: int) = kAdd s (Routes + cpu * 32<bytes>)

let hvMsiMode (vm: KPtr) (slot: int) : int =
    if slotValid slot then kRd8 (slotPtr vm slot) 0<bytes> else 0

let hvMsiCfgSize (vm: KPtr) (slot: int) : int =
    let mode = hvMsiMode vm slot
    if mode = 1 then 24 elif mode = 2 then 12 else 0

let hvMsixEnabled (vm: KPtr) (slot: int) : bool =
    hvMsiMode vm slot = 2 && ctrl (slotPtr vm slot) &&& 0x8000 <> 0

let private aligned (off: int) (size: int) =
    (size = 1 || size = 2 || size = 4 || size = 8) && off >= 0 && off &&& (size - 1) = 0

let private readSized (p: KPtr) (off: int<bytes>) (size: int) : int64 =
    if size = 1 then int64 (kRd8 p off)
    elif size = 2 then int64 (kRd16 p off)
    elif size = 4 then int64 (uint32 (kRd32 p off))
    else kRd64 p off

let private clearSlotDirty (vm: KPtr) (slot: int) =
    kWr32 vm DirtySlots (kRd32 vm DirtySlots &&& ~~~(1 <<< slot))

let hvMsiDiscardPending (vm: KPtr) (slot: int) : unit =
    if hvMsiMode vm slot <> 0 then
        let s = slotPtr vm slot
        kWr32 s Pending 0
        if kRd8 s DirtyCpus <> 0 then
            kWr8 s DirtyCpus 0
            kZero (kAdd s Routes) (8 * 32<bytes>)
            clearSlotDirty vm slot

let hvMsiReset (vm: KPtr) (slot: int) : unit =
    let mode = hvMsiMode vm slot
    if mode <> 0 then
        let s = slotPtr vm slot
        let n = count s
        clearSlotDirty vm slot
        kZero s (SlotBytes * 1<bytes>)
        kWr8 s 0<bytes> mode
        kWr8 s 1<bytes> n
        if mode = 1 then
            // 64-bit address capable, per-vector mask capable, MMC=0.
            kWr16 s 2<bytes> 0x180
        else
            kWr16 s 2<bytes> (n - 1)
            kWr32 s 4<bytes> TableBar // BIR 0
            kWr32 s 8<bytes> PbaBar
            let mutable i = 0
            while i < n do
                kWr32 (tableEntry s i) 12<bytes> 1
                i <- i + 1

let hvMsiAttach (vm: KPtr) (slot: int) (mode: int) (entries: int) : unit =
    if slotValid slot && ((mode = 1 && entries = 1) || (mode = 2 && entries > 0 && entries <= EntryCount)) then
        let s = slotPtr vm slot
        kWr8 s 0<bytes> mode
        kWr8 s 1<bytes> entries
        hvMsiReset vm slot

let hvMsiClear (vm: KPtr) : unit = kZero (kAdd vm (VmMsi * 1<bytes>)) 0x4000<bytes>

let private tryEdge (vm: KPtr) (cpu: int) (vector: int) =
    let r = vmVcpu vm cpu
    r <> 0 && ringTryWriteWake r (HVM_IRQ ||| vector) = 1

let private emit (vm: KPtr) (slot: int) (s: KPtr) (cpu: int) (vector: int) =
    let bits = routeBits s cpu
    if bm256Test bits vector = 0 && not (tryEdge vm cpu vector) then
        bm256Set bits vector
        kWr8 s DirtyCpus (kRd8 s DirtyCpus ||| (1 <<< cpu))
        kWr32 vm DirtySlots (kRd32 vm DirtySlots ||| (1 <<< slot))

let hvMsiRetry (vm: KPtr) =
    let mutable blocked = 0
    let dirty = kRd32 vm DirtySlots
    if dirty <> 0 then
        let mutable slot = 0
        while slot < SlotCount do
            if dirty &&& (1 <<< slot) <> 0 then
                let s = slotPtr vm slot
                let mutable cpus = kRd8 s DirtyCpus
                let mutable cpu = 0
                while cpus >>> cpu <> 0 do
                    if cpus &&& (1 <<< cpu) <> 0 then
                        let bits = routeBits s cpu
                        let mutable vector = bm256High bits
                        while vector >= 0 && tryEdge vm cpu vector do
                            bm256Clr bits vector
                            vector <- bm256High bits
                        if vector < 0 then cpus <- cpus &&& ~~~(1 <<< cpu)
                    cpu <- cpu + 1
                kWr8 s DirtyCpus cpus
                blocked <- blocked ||| cpus
                if cpus = 0 then clearSlotDirty vm slot
            slot <- slot + 1
    blocked

let private route (vm: KPtr) (slot: int) (s: KPtr) (addr: int64) (data: int) =
    let vector = data &&& 0xFF
    // Native APIC messages only: no interrupt remapping, extended destination
    // IDs or non-fixed delivery. Accept the (ignored for edge) assert bit.
    if addr &&& ~~~0xFF00CL = 0xFEE00000L && vector >= 16 && data &&& ~~~0x40FF = 0 then
        let dest = int ((addr >>> 12) &&& 0xFFL)
        let n = int (kRd64 vm (VM_NVCPU * 1<bytes>))
        if addr &&& 4L <> 0L || dest = 0xFF then
            // IDs 0..7 have fixed cluster-zero logical IDs (one bit per CPU).
            let targets = dest &&& ((1 <<< n) - 1)
            let mutable cpu = 0
            while targets >>> cpu <> 0 do
                if targets &&& (1 <<< cpu) <> 0 then emit vm slot s cpu vector
                cpu <- cpu + 1
        elif dest < n then emit vm slot s dest vector

let private enabled (mode: int) (control: int) =
    if mode = 1 then control &&& 1 <> 0 else control &&& 0x8000 <> 0

let private masked (s: KPtr) (mode: int) (control: int) (index: int) =
    if mode = 1 then kRd32 s 16<bytes> &&& 1 <> 0
    else control &&& 0x4000 <> 0 || kRd32 (tableEntry s index) 12<bytes> &&& 1 <> 0

let private emitEntry (vm: KPtr) (slot: int) (s: KPtr) (mode: int) (index: int) =
    if mode = 1 then
        route vm slot s (kRd64 s 4<bytes>) (kRd16 s 12<bytes>)
    else
        let p = tableEntry s index
        route vm slot s (kRd64 p 0<bytes>) (kRd32 p 8<bytes>)

let private flushPending (vm: KPtr) (slot: int) (s: KPtr) (mode: int) =
    let control = ctrl s
    let mutable p = kRd32 s Pending
    if p <> 0 && enabled mode control then
        let mutable left = uint32 p
        let mutable index = 0
        while left <> 0u do
            if left &&& 1u <> 0u && not (masked s mode control index) then
                emitEntry vm slot s mode index
                p <- p &&& ~~~(1 <<< index)
            left <- left >>> 1
            index <- index + 1
        kWr32 s Pending p

let hvMsiRaise (vm: KPtr) (slot: int) (index: int) : unit =
    let mode = hvMsiMode vm slot
    if mode <> 0 && index >= 0 then
        let s = slotPtr vm slot
        if index < count s then
            let control = ctrl s
            if enabled mode control then
                if masked s mode control index then kWr32 s Pending (kRd32 s Pending ||| (1 <<< index))
                else emitEntry vm slot s mode index

// Root owns capability ID and next-pointer bytes; include only the body
// even when a guest accesses the whole first dword.
let hvMsiCfgRead (vm: KPtr) (slot: int) (off: int) (size: int) : int64 =
    if aligned off size && size <= 4 && off <= hvMsiCfgSize vm slot - size then
        if off >= 2 then readSized (slotPtr vm slot) (off * 1<bytes>) size
        elif off = 0 && size = 4 then int64 (ctrl (slotPtr vm slot)) <<< 16
        else 0L
    else hvSizeMask size

let private cfgMask (mode: int) (off: int) =
    if mode = 1 then
        if off = 2 || off = 16 then 1
        elif off = 4 then 0xFC
        elif off >= 5 && off <= 13 then 0xFF
        else 0
    elif off = 3 then 0xC0 else 0

let hvMsiCfgWrite (vm: KPtr) (slot: int) (off: int) (size: int) (value: int64) : unit =
    if aligned off size && size <= 4 && off <= hvMsiCfgSize vm slot - size then
        let s = slotPtr vm slot
        let mode = hvMsiMode vm slot
        let mutable i = 0
        while i < size do
            let mask = cfgMask mode (off + i)
            if mask <> 0 then
                let o = (off + i) * 1<bytes>
                kWr8 s o ((kRd8 s o &&& ~~~mask) ||| (int (value >>> (i * 8)) &&& mask))
            i <- i + 1
        let controlByte = if mode = 1 then 2 else 3
        if (off <= controlByte && off + size > controlByte) || (mode = 1 && off = 16) then
            flushPending vm slot s mode

let hvMsixBarOwns (vm: KPtr) (slot: int) (off: int) (size: int) : bool =
    hvMsiMode vm slot = 2 && aligned off size &&
    ((off >= TableBar && off - TableBar <= count (slotPtr vm slot) * 16 - size) ||
     (off >= PbaBar && off - PbaBar <= 8 - size))

let hvMsixBarRead (vm: KPtr) (slot: int) (off: int) (size: int) : int64 =
    if not (hvMsixBarOwns vm slot off size) then hvSizeMask size
    else
        let s = slotPtr vm slot
        if off >= PbaBar then
            // Unimplemented vector bits in the first PBA qword are zero.
            (int64 (uint32 (kRd32 s Pending)) >>> ((off - PbaBar) * 8)) &&& hvSizeMask size
        else readSized s (Table + (off - TableBar) * 1<bytes>) size

let hvMsixBarWrite (vm: KPtr) (slot: int) (off: int) (size: int) (value: int64) : unit =
    if off < PbaBar && hvMsixBarOwns vm slot off size then
        let s = slotPtr vm slot
        let o = off - TableBar
        let index = o / 16
        let p = tableEntry s index
        let first = o % 16
        let mutable i = 0
        while i < size do
            let field = first + i
            let byteValue = int (value >>> (i * 8))
            if field < 12 then kWr8 p (field * 1<bytes>) (byteValue &&& 0xFF)
            elif field = 12 then kWr8 p 12<bytes> (byteValue &&& 1)
            i <- i + 1
        if first <= 12 && first + size > 12 then
            let pending = kRd32 s Pending
            let bit = 1 <<< index
            let control = ctrl s
            if pending &&& bit <> 0 && enabled 2 control && not (masked s 2 control index) then
                emitEntry vm slot s 2 index
                kWr32 s Pending (pending &&& ~~~bit)
