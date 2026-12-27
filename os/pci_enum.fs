[<AutoOpen>]
module PciEnum

// ============================================================================
// PCI device table: every function on every bus, built once at boot
// ============================================================================
// Real machines put nearly everything (NVMe, Wi-Fi, NICs, dGPUs) behind PCIe
// root ports / switches on buses >= 1, so drivers must not scan bus 0 only.
// pciEnumInit () walks the hierarchy from bus 0 through every bridge the
// firmware configured (plus any other root bus the ECAM window decodes), then
// gives bus numbers to bridges the firmware left unconfigured, depth-first
// from the highest bus already in use, as Linux's pci_scan_bridge does
// (secondary = max + 1, subordinate = 0xFF while scanning below it, then the
// highest bus found below). Only bus numbers are assigned, not memory windows.
//
// The table lives in kernel pages (no GC heap): 64-byte entries sorted by
// bus/dev/fn, so bus-0 devices come first in the order the old per-driver bus-0
// loops saw them.
//
// Find API (index-based; -1 = no more matches):
//   pciFindClass cls sub prog start   next class match at index >= start
//                                     (sub/prog -1 = any)
//   pciFindId vid did start           did -1 = any device of that vendor
//   pciFindIds ids start              ids.[k] = vid ||| (did <<< 16), did 0xFFFF = any
//   pciIndexOf bus dev fn             index of that function or -1
//   pciBridgeToBus bus                bridge whose secondary bus is bus, or -1
// Entry fields: pciBusOf/pciDevOf/pciFnOf/pciVendorOf/pciDeviceOf/pciClassOf
// (class<<16 | sub<<8 | prog), pciRevOf, pciHdrOf, pciSecBusOf/pciSubBusOf
// (bridges, else -1), pciParentOf (bridge index above it, -1 on a root bus).
// Iterate: let mutable i = pciFindClass 1 8 2 0
//          while i >= 0 do (use i); i <- pciFindClass 1 8 2 (i + 1)

let private PCIE_SZ = 64<bytes>
let private PCIE_MAX = 512     // 8 pages
let private PE_BDF = 0<bytes>
let private PE_ID = 8<bytes>      // config dword 0x00: vendor | device<<16
let private PE_CLASS = 16<bytes>  // config dword 0x08: rev | prog<<8 | sub<<16 | class<<24
let private PE_HDR = 24<bytes>   // header type (bit 7 = multi-function)
let private PE_SUBSYS = 32<bytes> // type 0: dword 0x2C (subsystem vendor | id<<16), else 0
let private PE_SEC = 40<bytes>    // bridge: secondary bus, else -1
let private PE_SUB = 48<bytes>    // bridge: subordinate bus, else -1
let private PE_PARENT = 56<bytes> // parent index (-1 on a root bus); BDF during sort

let mutable private pciTab : KPtr = kptrNull
let mutable pciTabCount = 0
let mutable pciTabFull = 0     // functions that did not fit
let mutable pciMaxBus = 0      // highest bus number in use
let mutable pciLastBus = 0     // highest bus number we may use
let mutable pciAssigned = 0    // bridges we gave bus numbers to
let mutable pciAssignFail = 0  // unconfigured bridges left without one (bus space exhausted)
let mutable private pciBusSeen : KPtr = kptrNull // one byte per bus number

let private pciEnt (i: int) = kAdd pciTab (i * PCIE_SZ)
let private pciEntInt (i: int) (off: int<bytes>) = int (kRd64 (pciEnt i) off)
let pciCount () = pciTabCount
let pciEntBdf (i: int) : Bdf = pciEntInt i PE_BDF * 1<bdf>
let pciBusOf (i: int) = bdfBus (pciEntBdf i)
let pciDevOf (i: int) = bdfDev (pciEntBdf i)
let pciFnOf (i: int) = bdfFn (pciEntBdf i)
let pciVendorOf (i: int) = pciEntInt i PE_ID &&& 0xFFFF
let pciDeviceOf (i: int) = (pciEntInt i PE_ID >>> 16) &&& 0xFFFF
let pciClassOf (i: int) = (pciEntInt i PE_CLASS >>> 8) &&& 0xFFFFFF
let pciRevOf (i: int) = pciEntInt i PE_CLASS &&& 0xFF
let pciHdrOf (i: int) = pciEntInt i PE_HDR &&& 0x7F
let pciSubsysOf (i: int) = pciEntInt i PE_SUBSYS
let pciSecBusOf (i: int) = pciEntInt i PE_SEC
let pciSubBusOf (i: int) = pciEntInt i PE_SUB
let pciParentOf (i: int) = pciEntInt i PE_PARENT

// --- build --------------------------------------------------------------------

let pciSeen (bus: int) = kRd8 pciBusSeen (bus * 1<bytes>)

let pciNoteBus (bus: int) =
    kWr8 pciBusSeen (bus * 1<bytes>) 1
    if bus > pciMaxBus then pciMaxBus <- bus

// Append one present function; parent = bridge index above it or -1
let private pciAddFn (bdf: Bdf) (id: int) (hdr: int) (parent: int) =
    if pciTabCount >= PCIE_MAX then pciTabFull <- pciTabFull + 1
    else
        let e = pciEnt pciTabCount
        kWr64 e PE_BDF (int64 bdf)
        kWr64 e PE_ID (int64 id)
        kWr64 e PE_CLASS (int64 (pciRd32 bdf 0x08<regoff>))
        kWr64 e PE_HDR (int64 hdr)
        kWr64 e PE_SUBSYS (if hdr &&& 0x7F = 0 then int64 (pciRd32 bdf 0x2C<regoff>) else 0L)
        kWr64 e PE_SEC -1L
        kWr64 e PE_SUB -1L
        kWr64 e PE_PARENT (int64 parent)
        pciTabCount <- pciTabCount + 1

let pciAddSlot (bus: int) (dev: int) (parent: int) =
    let bdf0 = bdfOf bus dev 0
    let id0 = pciRd32 bdf0 0x00<regoff>
    if (id0 &&& 0xFFFF) <> 0xFFFF then
        let hdr0 = pciRd8 bdf0 0x0E<regoff>
        pciAddFn bdf0 id0 hdr0 parent
        if hdr0 &&& 0x80 <> 0 then
            let mutable fn = 1
            while fn < 8 do
                let bdf = bdfOf bus dev fn
                let id = pciRd32 bdf 0x00<regoff>
                if (id &&& 0xFFFF) <> 0xFFFF then
                    pciAddFn bdf id (pciRd8 bdf 0x0E<regoff>) parent
                fn <- fn + 1

// Add every function on one bus (once per bus number)
let pciAddBus (bus: int) (parent: int) =
    if pciSeen bus = 0 then
        pciNoteBus bus
        let mutable dev = 0
        while dev < 32 do
            pciAddSlot bus dev parent
            dev <- dev + 1

let pciIsBridgeEnt (i: int) = if pciHdrOf i = 1 then 1 else 0

// Pass 1: follow the bridges the firmware configured (breadth-first over the
// table as it grows, so no recursion)
let pciWalkConfigured (from: int) =
    let mutable i = from
    while i < pciTabCount do
        if pciIsBridgeEnt i = 1 && pciSecBusOf i < 0 then
            let bdf = pciEntBdf i
            let r = pciRd32 bdf 0x18<regoff>
            let sec = (r >>> 8) &&& 0xFF
            let sub = (r >>> 16) &&& 0xFF
            // Secondary above its own bus, a sane subordinate, within range
            // and not already claimed by another bridge.
            if sec > bdfBus bdf && sub >= sec && sub <= pciLastBus && pciSeen sec = 0 then
                let e = pciEnt i
                kWr64 e PE_SEC (int64 sec)
                kWr64 e PE_SUB (int64 sub)
                if sub > pciMaxBus then pciMaxBus <- sub
                pciAddBus sec i
        i <- i + 1

// Pass 2: number one unconfigured bridge and everything below it, depth-first
let rec pciAssignBridge (i: int) =
    let sec = pciMaxBus + 1
    if sec > pciLastBus || pciSeen sec = 1 then pciAssignFail <- pciAssignFail + 1
    else
        let bdf = pciEntBdf i
        let old = pciRd32 bdf 0x18<regoff>
        let buses = (old &&& ~~~0xFFFFFF) ||| bdfBus bdf ||| (sec <<< 8)
        // primary | secondary | subordinate 0xFF while we look below it
        pciWr32 bdf 0x18<regoff> (buses ||| (0xFF <<< 16))
        pciAssigned <- pciAssigned + 1
        let first = pciTabCount
        pciAddBus sec i
        let last = pciTabCount
        let mutable k = first
        while k < last do
            if pciIsBridgeEnt k = 1 then pciAssignBridge k
            k <- k + 1
        let sub = pciMaxBus
        pciWr32 bdf 0x18<regoff> (buses ||| (sub <<< 16))
        let e = pciEnt i
        kWr64 e PE_SEC (int64 sec)
        kWr64 e PE_SUB (int64 sub)

let pciAssignUnconfigured () =
    let mutable i = 0
    while i < pciTabCount do
        if pciIsBridgeEnt i = 1 && pciSecBusOf i < 0 then pciAssignBridge i
        i <- i + 1

// Swap two 64-byte entries
let pciSwapEnt (a: int) (b: int) =
    let pa = pciEnt a
    let pb = pciEnt b
    let mutable k = 0<bytes>
    while k < PCIE_SZ do
        let t = kRd64 pa k
        kWr64 pa k (kRd64 pb k)
        kWr64 pb k t
        k <- k + 8<bytes>

// Parent indices -> parent BDFs (survive the sort)
let pciParentsToBdf () =
    let mutable i = 0
    while i < pciTabCount do
        let p = pciParentOf i
        if p >= 0 then kWr64 (pciEnt i) PE_PARENT (int64 (pciEntBdf p))
        i <- i + 1

let pciSortByBdf () =
    let mutable i = 1
    while i < pciTabCount do
        let mutable j = i
        let bdf = pciEntBdf i
        while j > 0 && pciEntBdf (j - 1) > bdf do
            pciSwapEnt (j - 1) j
            j <- j - 1
        i <- i + 1

let private pciIndexOfBdf (bdf: Bdf) =
    let mutable r = -1
    let mutable i = 0
    while i < pciTabCount && r < 0 do
        if pciEntBdf i = bdf then r <- i
        i <- i + 1
    r

let pciIndexOf (bus: int) (dev: int) (fn: int) =
    pciIndexOfBdf (bdfOf bus dev fn)

// Parent BDFs -> indices again
let pciParentsToIndex () =
    let mutable i = 0
    while i < pciTabCount do
        let parent = pciEntInt i PE_PARENT * 1<bdf>
        if parent >= 0<bdf> then kWr64 (pciEnt i) PE_PARENT (int64 (pciIndexOfBdf parent))
        i <- i + 1

// Other root buses the ECAM window decodes (e.g. extra host bridges): the old
// pciScan printed every ECAM bus, so keep finding devices there.
let pciSweepRoots () =
    if pciHasEcam () then
        let mutable b = 1
        while b <= pciLastBus do
            if pciSeen b = 0 && pciMaxBus < b then
                let before = pciTabCount
                let mutable dev = 0
                let mutable any = 0
                while dev < 32 && any = 0 do
                    if (pciRd32 (bdfOf b dev 0) 0x00<regoff> &&& 0xFFFF) <> 0xFFFF then any <- 1
                    dev <- dev + 1
                if any = 1 then
                    pciAddBus b -1
                    pciWalkConfigured before
            b <- b + 1

// Test knob (fw_cfg opt/fsc/pci_unconfig): clear the bus numbers of every
// bridge on bus 0 before the walk, as firmware that leaves bridges
// unconfigured would, so pass 2 has to number them (memory windows stay).
let pciUnconfigRoot () =
    let mutable dev = 0
    let mutable n = 0
    while dev < 32 do
        let mutable fn = 0
        let bdf0 = bdfOf 0 dev 0
        let nf = if (pciRd32 bdf0 0x00<regoff> &&& 0xFFFF) = 0xFFFF then 0
                 elif pciRd8 bdf0 0x0E<regoff> &&& 0x80 <> 0 then 8 else 1
        while fn < nf do
            let bdf = bdfOf 0 dev fn
            if (pciRd32 bdf 0x00<regoff> &&& 0xFFFF) <> 0xFFFF then
                if pciRd8 bdf 0x0E<regoff> &&& 0x7F = 1 then
                    let r = pciRd32 bdf 0x18<regoff>
                    pciWr32 bdf 0x18<regoff> (r &&& ~~~0xFFFFFF)
                    n <- n + 1
            fn <- fn + 1
        dev <- dev + 1
    putS "[PCI] test: cleared bus numbers of "
    putd n
    putS " root bridges\n"

// Capture config-space values during enumeration, after the sort. Never
// size a BAR, change decoding, or touch PCI hardware from the diagnostics UI.
let mutable private bootBars = kptrNull
let private pciBarSlot i bar = (i * 6 + bar) * 4<bytes>
let pciBootBar i bar = if kIsNull bootBars then 0 else kRd32 bootBars (pciBarSlot i bar)

let private pciCaptureBars () =
    if pciTabCount > 0 then
        let rows = pageAllocContiguousK ((pciTabCount * 24 + pageSize - 1) / pageSize)
        if not (kIsNull rows) then
            for i = 0 to pciTabCount - 1 do
                let bars = if pciHdrOf i = 0 then 6 elif pciHdrOf i = 1 then 2 else 0
                for bar = 0 to 5 do
                    let value =
                        if bar >= bars then 0
                        else pciRd32 (pciEntBdf i) ((0x10 + bar * 4) * 1<regoff>)
                    kWr32 rows (pciBarSlot i bar) value
            bootBars <- rows

let pciEnumInit () =
    if kIsNull pciTab then
        pciTab <- pageAllocContiguousK (PCIE_MAX * PCIE_SZ / (pageSize * 1<bytes>))
        if kIsNull pciTab then failwith "PCI: no pages for the device table"
        pciBusSeen <- pageAllocK ()
        if kIsNull pciBusSeen then failwith "PCI: no page for the bus map"
        kZero pciBusSeen 256<bytes>
        irqRoutesInit ()
        pciLastBus <- if pciHasEcam () then pciEcamBusEnd else 255
        pciTabCount <- 0
        pciMaxBus <- 0
        if fwcfgFind "opt/fsc/pci_unconfig" <> 0 then pciUnconfigRoot ()
        pciAddBus 0 -1
        pciWalkConfigured 0
        pciSweepRoots ()
        pciAssignUnconfigured ()
        pciParentsToBdf ()
        pciSortByBdf ()
        pciParentsToIndex ()
        pciCaptureBars ()
    putS "[PCI] table: "
    putd pciTabCount
    putS " functions, buses 0-"
    putd pciMaxBus
    putS ", bridges numbered "
    putd pciAssigned
    if pciAssignFail > 0 then
        putS " unnumbered "
        putd pciAssignFail
    if pciTabFull > 0 then
        putS " DROPPED "
        putd pciTabFull
    nl ()

// --- find ----------------------------------------------------------------------

let pciFindClass (cls: int) (sub: int) (prog: int) (start: int) =
    let mutable r = -1
    let mutable i = if start < 0 then 0 else start
    while i < pciTabCount && r < 0 do
        let c = pciClassOf i
        if (c >>> 16) = cls
           && (sub < 0 || ((c >>> 8) &&& 0xFF) = sub)
           && (prog < 0 || (c &&& 0xFF) = prog) then r <- i
        i <- i + 1
    r

let pciFindId (vid: int) (did: int) (start: int) =
    let mutable r = -1
    let mutable i = if start < 0 then 0 else start
    while i < pciTabCount && r < 0 do
        if pciVendorOf i = vid && (did < 0 || pciDeviceOf i = did) then r <- i
        i <- i + 1
    r

let pciIdMatch (ids: int[]) (i: int) =
    let v = pciVendorOf i
    let d = pciDeviceOf i
    let mutable hit = 0
    let mutable k = 0
    while k < ids.Length && hit = 0 do
        let w = ids.[k]
        let wd = (w >>> 16) &&& 0xFFFF
        if (w &&& 0xFFFF) = v && (wd = 0xFFFF || wd = d) then hit <- 1
        k <- k + 1
    hit

let pciFindIds (ids: int[]) (start: int) =
    let mutable r = -1
    let mutable i = if start < 0 then 0 else start
    while i < pciTabCount && r < 0 do
        if pciIdMatch ids i = 1 then r <- i
        i <- i + 1
    r

// Bridge whose secondary bus is bus (-1 for a root bus)
let pciBridgeToBus (bus: int) =
    let mutable r = -1
    let mutable i = 0
    while i < pciTabCount && r < 0 do
        if pciSecBusOf i = bus then r <- i
        i <- i + 1
    r

// Config dword of table entry i
let pciEntRead32 (i: int) (off: int) = pciRd32 (pciEntBdf i) (off * 1<regoff>)

// The boot log's "[PCI] Bus scan" listing, from the table (same lines as the
// old pciScan, which walked every ECAM bus in bus/dev/fn order)
let pciTablePrint () =
    let mutable i = 0
    while i < pciTabCount do
        let bdf = pciEntBdf i
        pciPrintDev (bdfBus bdf) (bdfDev bdf) (bdfFn bdf) (pciRd32 bdf 0x00<regoff>)
        i <- i + 1
