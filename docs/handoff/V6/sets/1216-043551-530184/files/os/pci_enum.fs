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
// The table lives in pageAlloc'd pages (no GC heap): 64-byte entries sorted by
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

let PCIE_SZ = 64
let PCIE_MAX = 512             // 8 pages
let PE_BDF = 0                 // bus<<8 | dev<<3 | fn
let PE_ID = 8                  // config dword 0x00: vendor | device<<16
let PE_CLASS = 16              // config dword 0x08: rev | prog<<8 | sub<<16 | class<<24
let PE_HDR = 24                // header type (bit 7 = multi-function)
let PE_SUBSYS = 32             // type 0: dword 0x2C (subsystem vendor | id<<16), else 0
let PE_SEC = 40                // bridge: secondary bus, else -1
let PE_SUB = 48                // bridge: subordinate bus, else -1
let PE_PARENT = 56             // BDF of the bridge above (-1 on a root bus); index after sort

let mutable pciTab = 0
let mutable pciTabCount = 0
let mutable pciTabFull = 0     // functions that did not fit
let mutable pciMaxBus = 0      // highest bus number in use
let mutable pciLastBus = 0     // highest bus number we may use
let mutable pciAssigned = 0    // bridges we gave bus numbers to
let mutable pciAssignFail = 0  // unconfigured bridges left without one (bus space exhausted)
let mutable pciBusSeen = 0     // one byte per bus number

let pciEnt (i: int) = pciTab + i * PCIE_SZ
let pciCount () = pciTabCount
let pciBusOf (i: int) = (ptrRead64 (pciEnt i + PE_BDF) >>> 8) &&& 0xFF
let pciDevOf (i: int) = (ptrRead64 (pciEnt i + PE_BDF) >>> 3) &&& 0x1F
let pciFnOf (i: int) = ptrRead64 (pciEnt i + PE_BDF) &&& 7
let pciVendorOf (i: int) = ptrRead64 (pciEnt i + PE_ID) &&& 0xFFFF
let pciDeviceOf (i: int) = (ptrRead64 (pciEnt i + PE_ID) >>> 16) &&& 0xFFFF
let pciClassOf (i: int) = (ptrRead64 (pciEnt i + PE_CLASS) >>> 8) &&& 0xFFFFFF
let pciRevOf (i: int) = ptrRead64 (pciEnt i + PE_CLASS) &&& 0xFF
let pciHdrOf (i: int) = ptrRead64 (pciEnt i + PE_HDR) &&& 0x7F
let pciSubsysOf (i: int) = ptrRead64 (pciEnt i + PE_SUBSYS)
let pciSecBusOf (i: int) = ptrRead64 (pciEnt i + PE_SEC)
let pciSubBusOf (i: int) = ptrRead64 (pciEnt i + PE_SUB)
let pciParentOf (i: int) = ptrRead64 (pciEnt i + PE_PARENT)

// --- build --------------------------------------------------------------------

let pciSeen (bus: int) = ptrRead8 (pciBusSeen + bus)

let pciNoteBus (bus: int) =
    ptrWrite8 (pciBusSeen + bus) 1
    if bus > pciMaxBus then pciMaxBus <- bus

// Append one present function; parent = bridge index above it or -1
let pciAddFn (bus: int) (dev: int) (fn: int) (id: int) (parent: int) =
    if pciTabCount >= PCIE_MAX then pciTabFull <- pciTabFull + 1
    else
        let e = pciEnt pciTabCount
        let hdr = (pciRead32 bus dev fn 0x0C >>> 16) &&& 0xFF
        ptrWrite64 (e + PE_BDF) ((bus <<< 8) ||| (dev <<< 3) ||| fn)
        ptrWrite64 (e + PE_ID) id
        ptrWrite64 (e + PE_CLASS) (pciRead32 bus dev fn 0x08)
        ptrWrite64 (e + PE_HDR) hdr
        ptrWrite64 (e + PE_SUBSYS) (if hdr &&& 0x7F = 0 then pciRead32 bus dev fn 0x2C else 0)
        ptrWrite64 (e + PE_SEC) -1
        ptrWrite64 (e + PE_SUB) -1
        ptrWrite64 (e + PE_PARENT) parent
        pciTabCount <- pciTabCount + 1

let pciAddSlot (bus: int) (dev: int) (parent: int) =
    let id0 = pciRead32 bus dev 0 0x00
    if (id0 &&& 0xFFFF) <> 0xFFFF then
        pciAddFn bus dev 0 id0 parent
        let nfunc = if pciIsMultiFunc bus dev = 1 then 8 else 1
        let mutable fn = 1
        while fn < nfunc do
            let id = pciRead32 bus dev fn 0x00
            if (id &&& 0xFFFF) <> 0xFFFF then pciAddFn bus dev fn id parent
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

// A bridge the firmware configured: secondary above its own bus, a sane
// subordinate, inside our bus range and not already claimed by another bridge
let pciBridgeConfigured (i: int) =
    let bus = pciBusOf i
    let r = pciRead32 bus (pciDevOf i) (pciFnOf i) 0x18
    let sec = (r >>> 8) &&& 0xFF
    let sub = (r >>> 16) &&& 0xFF
    if sec = 0 || sec <= bus || sub < sec || sub > pciLastBus then 0
    elif pciSeen sec = 1 then 0
    else 1

// Pass 1: follow the bridges the firmware configured (breadth-first over the
// table as it grows, so no recursion)
let pciWalkConfigured (from: int) =
    let mutable i = from
    while i < pciTabCount do
        if pciIsBridgeEnt i = 1 && pciSecBusOf i < 0 && pciBridgeConfigured i = 1 then
            let r = pciRead32 (pciBusOf i) (pciDevOf i) (pciFnOf i) 0x18
            let sec = (r >>> 8) &&& 0xFF
            let sub = (r >>> 16) &&& 0xFF
            ptrWrite64 (pciEnt i + PE_SEC) sec
            ptrWrite64 (pciEnt i + PE_SUB) sub
            if sub > pciMaxBus then pciMaxBus <- sub
            pciAddBus sec i
        i <- i + 1

// Pass 2: number one unconfigured bridge and everything below it, depth-first
let rec pciAssignBridge (i: int) =
    let bus = pciBusOf i
    let dev = pciDevOf i
    let fn = pciFnOf i
    let sec = pciMaxBus + 1
    if sec > pciLastBus || pciSeen sec = 1 then pciAssignFail <- pciAssignFail + 1
    else
        let old = pciRead32 bus dev fn 0x18
        // primary | secondary | subordinate 0xFF while we look below it
        pciWrite32 bus dev fn 0x18 ((old &&& ~~~0xFFFFFF) ||| bus ||| (sec <<< 8) ||| (0xFF <<< 16))
        pciAssigned <- pciAssigned + 1
        let first = pciTabCount
        pciAddBus sec i
        let last = pciTabCount
        let mutable k = first
        while k < last do
            if pciIsBridgeEnt k = 1 then pciAssignBridge k
            k <- k + 1
        let sub = pciMaxBus
        pciWrite32 bus dev fn 0x18 ((old &&& ~~~0xFFFFFF) ||| bus ||| (sec <<< 8) ||| (sub <<< 16))
        ptrWrite64 (pciEnt i + PE_SEC) sec
        ptrWrite64 (pciEnt i + PE_SUB) sub

let pciAssignUnconfigured () =
    let mutable i = 0
    while i < pciTabCount do
        if pciIsBridgeEnt i = 1 && pciSecBusOf i < 0 then pciAssignBridge i
        i <- i + 1

// Swap two 64-byte entries
let pciSwapEnt (a: int) (b: int) =
    let pa = pciEnt a
    let pb = pciEnt b
    let mutable k = 0
    while k < PCIE_SZ do
        let t = ptrRead64 (pa + k)
        ptrWrite64 (pa + k) (ptrRead64 (pb + k))
        ptrWrite64 (pb + k) t
        k <- k + 8

// Parent indices -> parent BDFs (survive the sort)
let pciParentsToBdf () =
    let mutable i = 0
    while i < pciTabCount do
        let p = pciParentOf i
        if p >= 0 then ptrWrite64 (pciEnt i + PE_PARENT) (ptrRead64 (pciEnt p + PE_BDF))
        i <- i + 1

let pciSortByBdf () =
    let mutable i = 1
    while i < pciTabCount do
        let mutable j = i
        while j > 0 && ptrRead64 (pciEnt (j - 1) + PE_BDF) > ptrRead64 (pciEnt j + PE_BDF) do
            pciSwapEnt (j - 1) j
            j <- j - 1
        i <- i + 1

let pciIndexOfBdf (bdf: int) =
    let mutable r = -1
    let mutable i = 0
    while i < pciTabCount && r < 0 do
        if ptrRead64 (pciEnt i + PE_BDF) = bdf then r <- i
        i <- i + 1
    r

let pciIndexOf (bus: int) (dev: int) (fn: int) =
    pciIndexOfBdf ((bus <<< 8) ||| (dev <<< 3) ||| fn)

// Parent BDFs -> indices again
let pciParentsToIndex () =
    let mutable i = 0
    while i < pciTabCount do
        let p = pciParentOf i
        if p >= 0 then ptrWrite64 (pciEnt i + PE_PARENT) (pciIndexOfBdf p)
        i <- i + 1

// Other root buses the ECAM window decodes (e.g. extra host bridges): the old
// pciScan printed every ECAM bus, so keep finding devices there.
let pciSweepRoots () =
    if pciEcamBase <> 0 then
        let mutable b = 1
        while b <= pciLastBus do
            if pciSeen b = 0 && pciMaxBus < b then
                let before = pciTabCount
                let mutable dev = 0
                let mutable any = 0
                while dev < 32 && any = 0 do
                    if (pciRead32 b dev 0 0x00 &&& 0xFFFF) <> 0xFFFF then any <- 1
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
        let nf = if (pciRead32 0 dev 0 0x00 &&& 0xFFFF) = 0xFFFF then 0
                 elif pciIsMultiFunc 0 dev = 1 then 8 else 1
        while fn < nf do
            if (pciRead32 0 dev fn 0x00 &&& 0xFFFF) <> 0xFFFF then
                if ((pciRead32 0 dev fn 0x0C >>> 16) &&& 0x7F) = 1 then
                    let r = pciRead32 0 dev fn 0x18
                    pciWrite32 0 dev fn 0x18 (r &&& ~~~0xFFFFFF)
                    n <- n + 1
            fn <- fn + 1
        dev <- dev + 1
    putS "[PCI] test: cleared bus numbers of "
    putd n
    putS " root bridges\n"

let pciEnumInit () =
    if pciTab = 0 then
        pciTab <- pageAllocContiguous (PCIE_MAX * PCIE_SZ / 4096)
        pciBusSeen <- pageAlloc ()
        let mutable k = 0
        while k < 256 do
            ptrWrite8 (pciBusSeen + k) 0
            k <- k + 1
        pciLastBus <- if pciEcamBase <> 0 then pciEcamBusEnd else 255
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
let pciEntRead32 (i: int) (off: int) = pciRead32 (pciBusOf i) (pciDevOf i) (pciFnOf i) off

// The boot log's "[PCI] Bus scan" listing, from the table (same lines as the
// old pciScan, which walked every ECAM bus in bus/dev/fn order)
let pciTablePrint () =
    let mutable i = 0
    while i < pciTabCount do
        let b = pciBusOf i
        let d = pciDevOf i
        let f = pciFnOf i
        pciPrintDev b d f (pciRead32 b d f 0x00)
        i <- i + 1
