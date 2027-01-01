[<AutoOpen>]
module HvPci

// VMM-private, segment 0. The vCPU uses only the fixed exit apertures.
let PCI_BAR_BASE = 0xD0000000L
let PCI_BAR_END = 0xE0000000L
let PCI_ECAM_BASE = 0xE0000000L
let PCI_ECAM_END = 0xF0000000L
let PCI_SLOTS = 10
let PCI_BAR_SIZE = 0x10000

let private pciState = 0x4000<bytes>
let private pciAddress = 0x4004<bytes>
let private pciIrqs = 0x4008<bytes>
let private pciHost = PCI_SLOTS
let private pciBridge = PCI_SLOTS + 1
let private msiCap = 0x50
let private pcieCap = 0x70
let private pciFn (vm: KPtr) (slot: int) = kAdd vm ((0x4100 + 0x110 * slot) * 1<bytes>)
let private downstream = 0x100<bytes> // zero = root bus; otherwise device number + 1
let private irqRequest = 0x104<bytes>
let private barFlags = 0x108<bytes>
let private shmBarSizeOff = 0x10C<bytes>

let pciEnabled (vm: KPtr) = kRd32 vm pciState <> 0
let pciPioPort (port: int) = port >= 0xCF8 && port <= 0xCFF
let pciEcamAddress (gpa: int64) = gpa >= PCI_ECAM_BASE && gpa < PCI_ECAM_END
let pciBarAddress (gpa: int64) = gpa >= PCI_BAR_BASE && gpa < PCI_BAR_END

let private cfgAccess (off: int) (size: int) (limit: int) =
    (size = 1 || size = 2 || size = 4) && off >= 0 && off <= limit - size && off &&& (size - 1) = 0

// Raw conventional configuration is written only by composition and by the
// masked guest-write decoder. Capability providers never mutate guest BARs.
let pciCfgGet (vm: KPtr) (slot: int) (off: int) (size: int) : int64 =
    let f = pciFn vm slot
    if size = 1 then int64 (kRd8 f (off * 1<bytes>))
    elif size = 2 then int64 (kRd16 f (off * 1<bytes>))
    else int64 (kRd32 f (off * 1<bytes>)) &&& 0xFFFFFFFFL

let pciCfgPut (vm: KPtr) (slot: int) (off: int) (size: int) (value: int64) =
    let f = pciFn vm slot
    if size = 1 then kWr8 f (off * 1<bytes>) (int value)
    elif size = 2 then kWr16 f (off * 1<bytes>) (int value)
    else kWr32 f (off * 1<bytes>) (int value)

let pciAddCap (vm: KPtr) (slot: int) (off: int) (capId: int) =
    let mutable link = 0x34
    let mutable next = int (pciCfgGet vm slot link 1)
    while next <> 0 && next <> off do
        link <- next + 1
        next <- int (pciCfgGet vm slot link 1)
    if next = 0 then
        pciCfgPut vm slot off 2 (int64 capId)
        pciCfgPut vm slot link 1 (int64 off)
        pciCfgPut vm slot 6 2 (pciCfgGet vm slot 6 2 ||| 0x10L)

let pciAttachMsi (vm: KPtr) (slot: int) =
    hvMsiAttach vm slot 1 1
    pciAddCap vm slot msiCap 0x05

let pciAttachMsix (vm: KPtr) (slot: int) (count: int) =
    hvMsiAttach vm slot 2 count
    pciAddCap vm slot msiCap 0x11

let private pciPresent (vm: KPtr) (slot: int) = pciCfgGet vm slot 0 2 <> 0L
let pciCommand (vm: KPtr) (slot: int) = int (pciCfgGet vm slot 4 2)
let private pciPortDevice (vm: KPtr) (slot: int) = kRd32 (pciFn vm slot) downstream - 1
let pciBridgeInReset (vm: KPtr) = pciCfgGet vm pciBridge 0x3E 2 &&& 0x40L <> 0L
let pciBehindBridge (vm: KPtr) (slot: int) = pciPortDevice vm slot >= 0

let pciBusMaster (vm: KPtr) (slot: int) =
    pciCommand vm slot &&& 4 <> 0 &&
    (not (pciBehindBridge vm slot) || (not (pciBridgeInReset vm) && pciCommand vm pciBridge &&& 4 <> 0))

let private pciIdentity vm slot vendor device classCode header =
    pciCfgPut vm slot 0 2 (int64 vendor)
    pciCfgPut vm slot 2 2 (int64 device)
    pciCfgPut vm slot 8 4 ((int64 classCode <<< 8) ||| 1L)
    pciCfgPut vm slot 0xE 1 (int64 header)

let private pciAddPcie vm slot rootPort =
    pciAddCap vm slot pcieCap 0x10
    // Version 1 root port (type 4) and endpoint (type 0). Only endpoints
    // implement Function Level Reset; the port has secondary bus reset.
    pciCfgPut vm slot (pcieCap + 2) 2 (if rootPort then 0x41L else 1L)
    if not rootPort then pciCfgPut vm slot (pcieCap + 4) 4 0x10000000L
    pciCfgPut vm slot (pcieCap + 0xC) 4 0x11L       // 2.5 GT/s x1
    pciCfgPut vm slot (pcieCap + 0x12) 2 0x11L

let private pciInitBridge (vm: KPtr) =
    kZero (pciFn vm pciBridge) 0x110<bytes>
    pciIdentity vm pciBridge 0x1B36 0x000C 0x060400 1
    pciAddPcie vm pciBridge true
    pciCfgPut vm pciBridge 0x18 4 0x00010100L       // primary 0, secondary/subordinate 1
    pciCfgPut vm pciBridge 0x1C 2 0x00F0L           // I/O window closed
    pciCfgPut vm pciBridge 0x20 4 0x0000FFF0L       // memory window closed until enumerated
    pciCfgPut vm pciBridge 0x24 4 0x0001FFF1L       // 64-bit prefetchable window closed

// Cold initialization, before the composer attaches functions.
let pciReset (vm: KPtr) =
    kZero (kAdd vm pciState) 0x2000<bytes>
    hvMsiClear vm
    kWr32 vm pciState 1
    pciIdentity vm pciHost 0x1B36 0x0008 0x060000 0
    pciInitBridge vm

let private pciDefaultBar slot = PCI_BAR_BASE + int64 slot * int64 PCI_BAR_SIZE
let private pciPin vm slot = int (pciCfgGet vm slot 0x3D 1)
let private pciGsi vm slot =
    let pin = pciPin vm slot
    let dev = pciPortDevice vm slot
    if pin = 0 || pin > 4 then -1
    elif dev < 0 then 16 + ((slot + pin - 1) &&& 3)
    else 16 + ((PCI_SLOTS + dev + pin - 1) &&& 3)

let private pciResetBar vm slot =
    pciCfgPut vm slot 0x10 4 (pciDefaultBar slot ||| int64 (kRd32 (pciFn vm slot) barFlags))
    pciCfgPut vm slot 0x14 4 0L

let pciRegister (vm: KPtr) (slot: int) (vendor: int) (device: int) (classCode: int) (flags: int) =
    kZero (pciFn vm slot) 0x110<bytes>
    pciIdentity vm slot vendor device classCode 0
    kWr32 (pciFn vm slot) barFlags (flags &&& 0xC)
    pciResetBar vm slot
    pciCfgPut vm slot 0x2C 2 (int64 vendor)
    pciCfgPut vm slot 0x2E 2 (int64 device)
    pciCfgPut vm slot 0x3D 1 1L                   // INTA# unless transport omits it
    pciCfgPut vm slot 0x3C 1 (int64 (pciGsi vm slot))
    pciAddPcie vm slot false

// Register a 64-bit prefetchable SHM BAR at BAR4/BAR5 (PCI config 0x20/0x24).
// `sizeBytes` must be a non-zero power of two (at least 4096).
let pciRegisterShmBar (vm: KPtr) (slot: int) (baseGpa: int64) (sizeBytes: int) =
    if slot >= 0 && slot < PCI_SLOTS && sizeBytes >= 4096 && (sizeBytes &&& (sizeBytes - 1)) = 0 then
        kWr32 (pciFn vm slot) shmBarSizeOff sizeBytes
        pciCfgPut vm slot 0x20 4 ((baseGpa &&& 0xFFFFFFF0L) ||| 0x0CL)
        pciCfgPut vm slot 0x24 4 ((baseGpa >>> 32) &&& 0xFFFFFFFFL)

// The root port supplies a point-to-point link to one optional function.
// Its bus number is always taken from the bridge registers, never from slot.
let pciPlaceBehindBridge (vm: KPtr) (slot: int) =
    kWr32 (pciFn vm slot) downstream 1
    let gsi = pciGsi vm slot
    if gsi >= 0 then pciCfgPut vm slot 0x3C 1 (int64 gsi)

let private pciMsiEnabled vm slot =
    let mode = hvMsiMode vm slot
    if mode = 0 then false
    else
        let ctrl = hvMsiCfgRead vm slot 2 2
        if mode = 1 then ctrl &&& 1L <> 0L else ctrl &&& 0x8000L <> 0L

let pciRefreshIntx (vm: KPtr) =
    let mutable levels = 0
    let mutable slot = 0
    while slot < PCI_SLOTS do
        if kRd32 (pciFn vm slot) irqRequest <> 0 && pciCommand vm slot &&& 0x400 = 0 &&
           (not (pciBehindBridge vm slot) || not (pciBridgeInReset vm)) && not (pciMsiEnabled vm slot) then
            let gsi = pciGsi vm slot
            if gsi >= 0 then levels <- levels ||| (1 <<< (gsi - 16))
        slot <- slot + 1
    let changed = levels ^^^ kRd32 vm pciIrqs
    if changed <> 0 then
        kWr32 vm pciIrqs levels
        let mutable n = 0
        while n < 4 do
            if changed &&& (1 <<< n) <> 0 then vIoapicSetIrq vm (16 + n) ((levels >>> n) &&& 1)
            n <- n + 1

let pciSetIntx (vm: KPtr) (slot: int) (asserted: bool) =
    let f = pciFn vm slot
    let state = if asserted then 1 else 0
    if state <> kRd32 f irqRequest then
        kWr32 f irqRequest state
        let status = pciCfgGet vm slot 6 2
        pciCfgPut vm slot 6 2 (if asserted && pciPin vm slot <> 0 then status ||| 8L else status &&& ~~~8L)
        pciRefreshIntx vm

let pciResetEndpoint (vm: KPtr) (slot: int) =
    pciSetIntx vm slot false
    hvMsiReset vm slot
    pciCfgPut vm slot 4 2 0L
    pciCfgPut vm slot 0xC 2 0L
    pciCfgPut vm slot 6 2 (pciCfgGet vm slot 6 2 &&& 0x10L)
    pciCfgPut vm slot (pcieCap + 8) 2 0L
    pciCfgPut vm slot (pcieCap + 0x10) 2 0L
    let gsi = pciGsi vm slot
    pciCfgPut vm slot 0x3C 1 (if gsi >= 0 then int64 gsi else 0L)
    pciResetBar vm slot

// Warm resets preserve the composer-owned topology and immutable capabilities.
let pciResetBus (vm: KPtr) =
    let mutable slot = 0
    while slot < PCI_SLOTS do
        if pciPresent vm slot then pciResetEndpoint vm slot
        slot <- slot + 1
    pciInitBridge vm
    kWr32 vm pciAddress 0
    pciRefreshIntx vm

let private pciDecode (vm: KPtr) (bus: int) (dev: int) (fn: int) =
    if fn <> 0 then -1
    elif bus = 0 then
        if dev = 0 then pciHost
        elif dev = PCI_SLOTS + 1 then pciBridge
        elif dev >= 1 && dev <= PCI_SLOTS && not (pciBehindBridge vm (dev - 1)) then dev - 1
        else -1
    else
        let buses = int (pciCfgGet vm pciBridge 0x18 4)
        let sec = (buses >>> 8) &&& 0xFF
        let sub = (buses >>> 16) &&& 0xFF
        if buses &&& 0xFF <> 0 || bus <> sec || sec > sub || pciBridgeInReset vm then -1
        else
            let mutable slot = 0
            while slot < PCI_SLOTS && pciPortDevice vm slot <> dev do slot <- slot + 1
            if slot = PCI_SLOTS then -1 else slot

let pciEcamTarget (vm: KPtr) (gpa: int64) (size: int) =
    let a = int (gpa - PCI_ECAM_BASE)
    let off = a &&& 0xFFF
    let slot =
        if pciEnabled vm && cfgAccess off size 0x1000 then
            pciDecode vm (a >>> 20) ((a >>> 15) &&& 31) ((a >>> 12) &&& 7)
        else -1
    struct (slot, off)

let pciPioAddressRead (vm: KPtr) (port: int) (size: int) =
    let off = port - 0xCF8
    if pciEnabled vm && cfgAccess off size 4 then
        ((int64 (kRd32 vm pciAddress) &&& 0xFFFFFFFFL) >>> (off * 8)) &&& hvSizeMask size
    else hvSizeMask size

let pciPioAddressWrite (vm: KPtr) (port: int) (size: int) (value: int64) =
    let off = port - 0xCF8
    if pciEnabled vm && cfgAccess off size 4 then
        let shift = off * 8
        let mask = hvSizeMask size <<< shift
        let x = (int64 (kRd32 vm pciAddress) &&& ~~~mask) ||| ((value <<< shift) &&& mask)
        kWr32 vm pciAddress (int x &&& 0x80FFFFFC)

let pciPioTarget (vm: KPtr) (port: int) (size: int) =
    let off = port - 0xCFC
    let a = kRd32 vm pciAddress
    let slot =
        if pciEnabled vm && a &&& 0x80000000 <> 0 && cfgAccess off size 4 then
            pciDecode vm ((a >>> 16) &&& 0xFF) ((a >>> 11) &&& 31) ((a >>> 8) &&& 7)
        else -1
    struct (slot, (a &&& 0xFC) + off)

let private pciMsiRange vm slot off =
    slot < PCI_SLOTS && off >= msiCap && off < msiCap + hvMsiCfgSize vm slot

let pciConfigRead (vm: KPtr) (slot: int) (off: int) (size: int) : int64 =
    if slot < 0 || not (pciPresent vm slot) then hvSizeMask size
    elif off >= 0x100 then 0L // no extended capabilities
    elif pciMsiRange vm slot off then
        let header = if off < msiCap + 2 then pciCfgGet vm slot off size else 0L
        header ||| hvMsiCfgRead vm slot (off - msiCap) size
    else pciCfgGet vm slot off size

let private pciMerge vm slot baseOff off size writable (value: int64) =
    let x = pciCfgGet vm slot baseOff 4
    let shift = (off - baseOff) * 8
    let mask = (hvSizeMask size <<< shift) &&& writable
    pciCfgPut vm slot baseOff 4 ((x &&& ~~~mask) ||| ((value <<< shift) &&& mask))

// Return an FLR request to the VMM, which owns the function's DMA fence.
// Initiate FLR is a write-one action, never a latched Device Control bit.
let pciConfigWrite (vm: KPtr) (slot: int) (off: int) (size: int) (value: int64) =
    if slot < 0 || off >= 0x100 || not (pciPresent vm slot) then false
    else
        let reg = off &&& ~~~3
        if pciMsiRange vm slot off then
            hvMsiCfgWrite vm slot (off - msiCap) size value
            pciRefreshIntx vm
        elif reg = 4 then
            let command = if slot = pciBridge then 0x0547L elif slot < PCI_SLOTS then 0x0546L else 0L
            let shift = (off - reg) * 8
            let clear = ((value &&& hvSizeMask size) <<< shift) &&& 0xF9000000L
            pciMerge vm slot reg off size command value
            pciCfgPut vm slot 6 2 (pciCfgGet vm slot 6 2 &&& ~~~(clear >>> 16))
            pciRefreshIntx vm
        elif reg = 0xC then pciMerge vm slot reg off size 0xFFFFL value
        elif slot < PCI_SLOTS && reg = 0x10 then
            // A sizing probe is an ordinary write to the implemented address
            // bits. The resulting address is outside the routed aperture.
            pciMerge vm slot reg off size 0xFFFF0000L value
        elif slot < PCI_SLOTS && reg = 0x14 && kRd32 (pciFn vm slot) barFlags &&& 4 <> 0 then
            pciMerge vm slot reg off size 0xFFFFFFFFL value
        elif slot < PCI_SLOTS && reg = 0x20 && kRd32 (pciFn vm slot) shmBarSizeOff <> 0 then
            let sz = int64 (kRd32 (pciFn vm slot) shmBarSizeOff) &&& 0xFFFFFFFFL
            let mask = ~~~(sz - 1L) &&& 0xFFFFFFF0L
            pciMerge vm slot reg off size mask value
        elif slot < PCI_SLOTS && reg = 0x24 && kRd32 (pciFn vm slot) shmBarSizeOff <> 0 then
            pciMerge vm slot reg off size 0xFFFFFFFFL value
        elif reg = 0x3C then
            let mask = if slot = pciBridge then 0x004300FFL else 0xFFL
            pciMerge vm slot reg off size mask value
            if slot = pciBridge then pciRefreshIntx vm
        elif slot = pciBridge && reg >= 0x18 && reg <= 0x30 then
            let mask =
                if reg = 0x1C then 0x0000F0F0L
                elif reg = 0x20 || reg = 0x24 then 0xFFF0FFF0L
                else 0xFFFFFFFFL
            pciMerge vm slot reg off size mask value
        elif slot <> pciHost && reg = pcieCap + 8 then pciMerge vm slot reg off size 0x781FL value
        elif slot <> pciHost && reg = pcieCap + 0x10 then pciMerge vm slot reg off size 0x0003L value
        slot < PCI_SLOTS && reg = pcieCap + 8 &&
        ((value &&& hvSizeMask size) <<< ((off - reg) * 8)) &&& 0x8000L <> 0L

let private pciBridgeWindow (vm: KPtr) (prefetch: bool) (first: int64) (last: int64) =
    if pciBridgeInReset vm || pciCommand vm pciBridge &&& 2 = 0 then false
    else
        // A bridge may route a prefetchable BAR through its ordinary window.
        let mem = pciCfgGet vm pciBridge 0x20 4
        let low = (mem &&& 0xFFF0L) <<< 16
        let high = (mem &&& 0xFFF00000L) ||| 0xFFFFFL
        if first >= low && last <= high then true
        elif not prefetch || pciCfgGet vm pciBridge 0x28 4 <> 0L then false
        else
            let pmem = pciCfgGet vm pciBridge 0x24 4
            let plow = (pmem &&& 0xFFF0L) <<< 16
            let phigh = (pmem &&& 0xFFF00000L) ||| 0xFFFFFL
            first >= plow && (last <= phigh || pciCfgGet vm pciBridge 0x2C 4 <> 0L)

let pciBarTarget (vm: KPtr) (gpa: int64) (size: int) =
    let mutable found = -1
    let mutable off = 0
    if pciEnabled vm && (size = 1 || size = 2 || size = 4 || size = 8) &&
       gpa &&& int64 (size - 1) = 0L && pciBarAddress gpa then
        let last = gpa + int64 (size - 1)
        let mutable slot = 0
        while slot < PCI_SLOTS && found < 0 do
            if pciCommand vm slot &&& 2 <> 0 then
                let flags = kRd32 (pciFn vm slot) barFlags
                let b = pciCfgGet vm slot 0x10 4 &&& 0xFFFF0000L
                let offset = gpa - b
                if offset >= 0L && offset <= int64 (PCI_BAR_SIZE - size) &&
                   (flags &&& 4 = 0 || pciCfgGet vm slot 0x14 4 = 0L) &&
                   (not (pciBehindBridge vm slot) || pciBridgeWindow vm (flags &&& 8 <> 0) gpa last) then
                    found <- slot
                    off <- int offset
            slot <- slot + 1
    struct (found, off)
