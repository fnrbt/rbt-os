/// Multi-level recursive FDT `ranges` address translator and SoC-agnostic device discovery.
///
/// Supports arbitrary bus nesting up to 8 levels (e.g., Apple Silicon `/arm-io` or `/soc`,
/// Qualcomm Snapdragon peripheral buses, QEMU `platform-bus`, and PCIe 3-cell `ranges` under
/// `pci-host-ecam-generic`), plus `compatible` matching for:
///   Console: arm,pl011 | apple,s5l-uart | qcom,geni-se-uart / qcom,geni-debug-uart
///   IrqChip: arm,gic-400 / arm,cortex-a15-gic | arm,gic-v3 | apple,aic / apple,aic2
///   PCIe:    pci-host-ecam-generic
///
/// Freestanding subset: uint64/bool scalars, while/if, literal shifts and direct calls only.
/// No heap, strings, arrays, globals or runtime support.
module ArmFdtRanges

[<Literal>]
let Invalid = 0xFFFFFFFFFFFFFFFFUL

// Console HAL kinds.
[<Literal>]
let ConsoleNone = 0UL
[<Literal>]
let ConsolePl011 = 1UL
[<Literal>]
let ConsoleAppleS5l = 2UL
[<Literal>]
let ConsoleQualcommGeni = 3UL
[<Literal>]
let ConsoleDw8250 = 4UL

// Simple-framebuffer pixel format codes.
[<Literal>]
let SimpleFbFmtNone = 0UL
[<Literal>]
let SimpleFbFmtXrgb8888 = 1UL
[<Literal>]
let SimpleFbFmtXbgr8888 = 2UL
[<Literal>]
let SimpleFbFmtRgb565 = 3UL

// IrqChip HAL kinds.
[<Literal>]
let IrqNone = 0UL
[<Literal>]
let IrqGicV2 = 1UL
[<Literal>]
let IrqGicV3 = 2UL
[<Literal>]
let IrqAppleAic = 3UL

// PCIe 3-cell address space codes (phys.hi bits [25:24]).
[<Literal>]
let PciSpaceIo = 1UL
[<Literal>]
let PciSpaceMem32 = 2UL
[<Literal>]
let PciSpaceMem64 = 3UL

[<Literal>]
let private MaxDepth = 8UL

// ---- Raw FDT reads -------------------------------------------------------------

let private readByte (addr: uint64) : uint64 =
    uint64 (Addr.kRd8 (Addr.kptrOf (int64 addr)) 0<bytes>)

let private be32 (at: uint64) : uint64 =
    (readByte at <<< 24) ||| (readByte (at + 1UL) <<< 16)
    ||| (readByte (at + 2UL) <<< 8) ||| readByte (at + 3UL)

let private be64 (at: uint64) : uint64 =
    (be32 at <<< 32) ||| be32 (at + 4UL)

let private readCells (at: uint64) (cells: uint64) : uint64 =
    if cells = 1UL then be32 at
    elif cells = 2UL then be64 at
    elif cells = 3UL then be64 (at + 4UL) // PCIe 3-cell: cell 0 is phys.hi, cells 1..2 are 64-bit address
    else 0UL

let private nulAt (at: uint64) (limit: uint64) (cap: uint64) : uint64 =
    if at >= limit then 0UL
    else
        let mutable stop = limit
        if limit - at > cap + 1UL then stop <- at + cap + 1UL
        let mutable p = at
        while p < stop && readByte p <> 0UL do
            p <- p + 1UL
        if p < stop then p else 0UL

let private align4 (at: uint64) : uint64 = (at + 3UL) &&& 0xFFFFFFFFFFFFFFFCUL

let private structStart (dtb: uint64) : uint64 = dtb + be32 (dtb + 8UL)
let private structEnd (dtb: uint64) : uint64 = structStart dtb + be32 (dtb + 36UL)
let private stringsStart (dtb: uint64) : uint64 = dtb + be32 (dtb + 12UL)
let private stringsEnd (dtb: uint64) : uint64 = stringsStart dtb + be32 (dtb + 32UL)

let private tokenNext (at: uint64) (limit: uint64) : uint64 =
    if at >= limit || limit - at < 4UL then 0UL
    else
        let tag = be32 at
        if tag = 1UL then
            let nul = nulAt (at + 4UL) limit 255UL
            if nul = 0UL then 0UL else align4 (nul + 1UL)
        elif tag = 3UL then
            if limit - at < 12UL then 0UL
            else
                let len = be32 (at + 4UL)
                if len > limit - at - 12UL then 0UL else align4 (at + 12UL + len)
        elif tag = 2UL || tag = 4UL || tag = 9UL then at + 4UL
        else 0UL

let private validBlob (dtb: uint64) (bound: uint64) : bool =
    ArmPlatform.dtbSize dtb bound <> 0UL

// ---- Text matching (up to 24 bytes, big-endian packed) -------------------------

let private textIs16 (at: uint64) (len: uint64) (want: uint64) (w0: uint64) (w1: uint64) : bool =
    if len <> want then false
    else
        let mutable a = 0UL
        let mutable b = 0UL
        let mutable i = 0UL
        while i < len do
            if i < 8UL then a <- (a <<< 8) ||| readByte (at + i)
            else b <- (b <<< 8) ||| readByte (at + i)
            i <- i + 1UL
        a = w0 && b = w1

let private textIs24 (at: uint64) (len: uint64) (want: uint64) (w0: uint64) (w1: uint64) (w2: uint64) : bool =
    if len <> want then false
    elif want <= 16UL then textIs16 at len want w0 w1
    else textIs16 at 16UL 16UL w0 w1 && textIs16 (at + 16UL) (want - 16UL) (want - 16UL) w2 0UL

let private sameBytes (a: uint64) (b: uint64) (len: uint64) : bool =
    let mutable i = 0UL
    while i < len && readByte (a + i) = readByte (b + i) do
        i <- i + 1UL
    i = len

let private findByte (at: uint64) (stop: uint64) (byteVal: uint64) : uint64 =
    let mutable p = at
    while p < stop && readByte p <> byteVal do
        p <- p + 1UL
    p

// ---- Node & property navigation ------------------------------------------------

let private nodeFrom (at: uint64) (limit: uint64) : uint64 =
    let mutable p = at
    while p <> 0UL && (be32 p = 3UL || be32 p = 4UL) do
        p <- tokenNext p limit
    if p <> 0UL && be32 p = 1UL then p else 0UL

let private rootNode (dtb: uint64) : uint64 =
    nodeFrom (structStart dtb) (structEnd dtb)

let private firstChild (node: uint64) (limit: uint64) : uint64 =
    nodeFrom (tokenNext node limit) limit

let private nextSibling (node: uint64) (limit: uint64) : uint64 =
    let mutable p = node
    let mutable depth = 0UL
    let mutable go = true
    while go && p <> 0UL do
        let tag = be32 p
        p <- tokenNext p limit
        if tag = 1UL then depth <- depth + 1UL
        elif tag = 2UL then
            depth <- depth - 1UL
            if depth = 0UL then go <- false
    nodeFrom p limit

let private propFrom (at: uint64) (limit: uint64) : uint64 =
    let mutable p = at
    while p <> 0UL && be32 p = 4UL do
        p <- tokenNext p limit
    if p <> 0UL && be32 p = 3UL then p else 0UL

let private propName (dtb: uint64) (prop: uint64) : uint64 =
    stringsStart dtb + be32 (prop + 8UL)

let private propNameLen (dtb: uint64) (prop: uint64) : uint64 =
    let name = propName dtb prop
    nulAt name (stringsEnd dtb) 63UL - name

let private propLen (prop: uint64) : uint64 = be32 (prop + 4UL)
let private propData (prop: uint64) : uint64 = prop + 12UL

let private propNamed (dtb: uint64) (node: uint64) (len: uint64) (w0: uint64) (w1: uint64) : uint64 =
    let limit = structEnd dtb
    let mutable prop = propFrom (tokenNext node limit) limit
    let mutable found = 0UL
    while found = 0UL && prop <> 0UL do
        if textIs16 (propName dtb prop) (propNameLen dtb prop) len w0 w1 then found <- prop
        else prop <- propFrom (tokenNext prop limit) limit
    found

let private propSpelled (dtb: uint64) (node: uint64) (at: uint64) (len: uint64) : uint64 =
    let limit = structEnd dtb
    let mutable prop = propFrom (tokenNext node limit) limit
    let mutable found = 0UL
    while found = 0UL && prop <> 0UL do
        if propNameLen dtb prop = len && sameBytes (propName dtb prop) at len then found <- prop
        else prop <- propFrom (tokenNext prop limit) limit
    found

let private childNamed (parent: uint64) (limit: uint64) (len: uint64) (w0: uint64) : uint64 =
    let mutable node = firstChild parent limit
    let mutable found = 0UL
    while found = 0UL && node <> 0UL do
        let name = node + 4UL
        if textIs16 name (nulAt name limit 255UL - name) len w0 0UL then found <- node
        else node <- nextSibling node limit
    found

let private childSpelled (parent: uint64) (limit: uint64) (at: uint64) (len: uint64) : uint64 =
    let mutable node = firstChild parent limit
    let mutable found = 0UL
    while found = 0UL && node <> 0UL do
        let name = node + 4UL
        if nulAt name limit 255UL - name = len && sameBytes name at len then found <- node
        else node <- nextSibling node limit
    found

let private valueIs (prop: uint64) (len: uint64) (w0: uint64) : bool =
    propLen prop = len + 1UL
    && textIs16 (propData prop) len len w0 0UL
    && readByte (propData prop + len) = 0UL

let private nodeEnabled (dtb: uint64) (node: uint64) : bool =
    let status = propNamed dtb node 6UL 0x737461747573UL 0UL // "status"
    status = 0UL
    || valueIs status 4UL 0x6F6B6179UL // "okay"
    || valueIs status 2UL 0x6F6BUL // "ok"

let private hasCompat (dtb: uint64) (node: uint64) (len: uint64) (w0: uint64) (w1: uint64) (w2: uint64) : bool =
    let prop = propNamed dtb node 10UL 0x636F6D7061746962UL 0x6C65UL // "compatib" "le"
    if prop = 0UL then false
    else
        let stop = propData prop + propLen prop
        let mutable p = propData prop
        let mutable found = false
        let mutable ok = true
        while ok && p < stop do
            let nul = nulAt p stop 0x200000UL
            if nul = 0UL then ok <- false
            else
                if textIs24 p (nul - p) len w0 w1 w2 then found <- true
                p <- nul + 1UL
        ok && found

/// #address-cells on `node` (1, 2, or 3; DT spec default is 2 if absent; 0UL if malformed).
let private nodeAddressCells (dtb: uint64) (node: uint64) : uint64 =
    let prop = propNamed dtb node 14UL 0x2361646472657373UL 0x2D63656C6C73UL // "#address-cells"
    if prop = 0UL then 2UL
    elif propLen prop <> 4UL then 0UL
    else
        let v = be32 (propData prop)
        if v >= 1UL && v <= 3UL then v else 0UL

/// #size-cells on `node` (1 or 2; DT spec default is 1 if absent; 0UL if malformed).
let private nodeSizeCells (dtb: uint64) (node: uint64) : uint64 =
    let prop = propNamed dtb node 11UL 0x2373697A652D6365UL 0x6C6C73UL // "#size-cells"
    if prop = 0UL then 1UL
    elif propLen prop <> 4UL then 0UL
    else
        let v = be32 (propData prop)
        if v = 1UL || v = 2UL then v else 0UL

// ---- Multi-level Recursive `ranges` Translation --------------------------------

/// Translate a single bus step: `(childHi, childAddr, size)` in `busNode`'s child space
/// into `parentNode`'s address space using `busNode`'s `ranges` property.
/// Returns the translated address, or `Invalid` if no range matches or malformed.
let private translateOneStep
    (dtb: uint64) (busNode: uint64) (parentNode: uint64)
    (childHi: uint64) (childAddr: uint64) (size: uint64) : uint64 =
    let childAc = nodeAddressCells dtb busNode
    let childSc = nodeSizeCells dtb busNode
    let parentAc = nodeAddressCells dtb parentNode
    let ranges = propNamed dtb busNode 6UL 0x72616E676573UL 0UL // "ranges"
    if childAc = 0UL || childSc = 0UL || parentAc = 0UL || ranges = 0UL then Invalid
    else
        let len = propLen ranges
        if len = 0UL then
            // Empty `ranges`: 1:1 identity mapping.
            if parentAc = 1UL && childAddr > 0xFFFFFFFFUL then Invalid
            else childAddr
        else
            let step = (childAc + parentAc + childSc) <<< 2
            if step = 0UL then Invalid
            else
                let mutable left = len
                while left >= step do
                    left <- left - step
                if left <> 0UL then Invalid
                else
                    let mutable p = propData ranges
                    let stop = p + len
                    let mutable found = Invalid
                    while found = Invalid && p < stop do
                        let rChildHi = if childAc = 3UL then be32 p else 0UL
                        let rChildAddr = readCells p childAc
                        let rParentAddr = readCells (p + (childAc <<< 2)) parentAc
                        let rSize = readCells (p + ((childAc + parentAc) <<< 2)) childSc
                        let spaceMatch =
                            if childAc = 3UL then
                                ((childHi &&& 0x03000000UL) = (rChildHi &&& 0x03000000UL))
                            else true
                        if spaceMatch
                           && rSize <> 0UL
                           && rChildAddr <= Invalid - rSize
                           && rParentAddr <= Invalid - rSize
                           && childAddr >= rChildAddr then
                            let delta = childAddr - rChildAddr
                            if delta < rSize && size <= rSize - delta then
                                let mapped = rParentAddr + delta
                                if mapped <= Invalid - size then found <- mapped
                        p <- p + step
                    found

/// Find the direct parent of `targetNode` inside a validated FDT (0UL if `targetNode` is root or not found).
let private parentOf (dtb: uint64) (targetNode: uint64) : uint64 =
    let limit = structEnd dtb
    let mutable p = structStart dtb
    let mutable depth = 0UL
    let mutable a0 = 0UL
    let mutable a1 = 0UL
    let mutable a2 = 0UL
    let mutable a3 = 0UL
    let mutable a4 = 0UL
    let mutable a5 = 0UL
    let mutable a6 = 0UL
    let mutable a7 = 0UL
    let mutable found = 0UL
    let mutable go = true
    while go && p <> 0UL && p < limit do
        let tag = be32 p
        if tag = 1UL then
            if p = targetNode then
                if depth = 1UL then found <- a0
                elif depth = 2UL then found <- a1
                elif depth = 3UL then found <- a2
                elif depth = 4UL then found <- a3
                elif depth = 5UL then found <- a4
                elif depth = 6UL then found <- a5
                elif depth = 7UL then found <- a6
                elif depth = 8UL then found <- a7
                go <- false
            else
                if depth = 0UL then a0 <- p
                elif depth = 1UL then a1 <- p
                elif depth = 2UL then a2 <- p
                elif depth = 3UL then a3 <- p
                elif depth = 4UL then a4 <- p
                elif depth = 5UL then a5 <- p
                elif depth = 6UL then a6 <- p
                elif depth = 7UL then a7 <- p
                depth <- depth + 1UL
        elif tag = 2UL then
            if depth > 0UL then depth <- depth - 1UL
        elif tag = 9UL then
            go <- false
        p <- tokenNext p limit
    found

/// Recursively (iteratively up the ancestor chain, up to MaxDepth levels) translate
/// `(childHi, childAddr, size)` expressed in `busNode`'s child address space all the way
/// to CPU physical address space.
/// If `busNode` is the root node, returns `childAddr` directly (after wrap check).
let translateFromBus
    (dtb: uint64) (bound: uint64) (busNode: uint64)
    (childHi: uint64) (childAddr: uint64) (size: uint64) : uint64 =
    if not (validBlob dtb bound) || busNode = 0UL || size = 0UL then Invalid
    else
        let root = rootNode dtb
        let mutable curBus = busNode
        let mutable curHi = childHi
        let mutable curAddr = childAddr
        let mutable steps = 0UL
        let mutable ok = curAddr <= Invalid - size
        while ok && curBus <> root do
            if steps >= MaxDepth then ok <- false
            else
                let parent = parentOf dtb curBus
                if parent = 0UL then ok <- false
                else
                    let nextAddr = translateOneStep dtb curBus parent curHi curAddr size
                    if nextAddr = Invalid then ok <- false
                    else
                        curAddr <- nextAddr
                        curHi <- 0UL
                        curBus <- parent
                        steps <- steps + 1UL
        if ok then curAddr else Invalid

/// Resolve an arbitrary nested absolute FDT path (e.g., `/soc/serial@235200000` or `/pl011@9000000`)
/// to its FDT_BEGIN_NODE address; 0UL if not found.
let findNodeByPath (dtb: uint64) (bound: uint64) (pathAddr: uint64) (pathLen: uint64) : uint64 =
    if not (validBlob dtb bound) || pathLen = 0UL || readByte pathAddr <> 0x2FUL then 0UL
    else
        let limit = structEnd dtb
        let stop = pathAddr + pathLen
        let mutable cur = rootNode dtb
        let mutable p = pathAddr + 1UL
        let mutable depth = 0UL
        while cur <> 0UL && p < stop do
            let slash = findByte p stop 0x2FUL
            let segLen = slash - p
            if segLen = 0UL || depth >= MaxDepth then cur <- 0UL
            else
                cur <- childSpelled cur limit p segLen
                depth <- depth + 1UL
                p <- if slash < stop then slash + 1UL else stop
        cur

/// Extract and translate `reg` entry `regIndex` of `node` (at any depth in the FDT!) to CPU physical
/// base (`wantSize = false`) or byte size (`wantSize = true`). Returns `Invalid` on error.
let private nodeRegQuery (dtb: uint64) (bound: uint64) (node: uint64) (regIndex: uint64) (wantSize: bool) : uint64 =
    if not (validBlob dtb bound) || node = 0UL then Invalid
    else
        let bus = parentOf dtb node
        if bus = 0UL then Invalid
        else
            let ac = nodeAddressCells dtb bus
            let sc = nodeSizeCells dtb bus
            let reg = propNamed dtb node 3UL 0x726567UL 0UL // "reg"
            if ac = 0UL || sc = 0UL || reg = 0UL then Invalid
            else
                let step = (ac + sc) <<< 2
                let len = propLen reg
                if step = 0UL || len = 0UL then Invalid
                else
                    let mutable left = len
                    let mutable count = 0UL
                    while left >= step do
                        left <- left - step
                        count <- count + 1UL
                    if left <> 0UL || regIndex >= count then Invalid
                    else
                        let entry = propData reg + regIndex * step
                        let childHi = if ac = 3UL then be32 entry else 0UL
                        let childAddr = readCells entry ac
                        let size = readCells (entry + (ac <<< 2)) sc
                        if size = 0UL then Invalid
                        else
                            let cpuAddr = translateFromBus dtb bound bus childHi childAddr size
                            if cpuAddr = Invalid then Invalid
                            elif wantSize then size
                            else cpuAddr

let translateNodeRegBase (dtb: uint64) (bound: uint64) (node: uint64) (regIndex: uint64) : uint64 =
    nodeRegQuery dtb bound node regIndex false

let translateNodeRegSize (dtb: uint64) (bound: uint64) (node: uint64) (regIndex: uint64) : uint64 =
    nodeRegQuery dtb bound node regIndex true

// ---- Tree-wide `compatible` Discovery ------------------------------------------

let private matchConsoleCompat (dtb: uint64) (node: uint64) : uint64 =
    if hasCompat dtb node 9UL 0x61726D2C706C3031UL 0x31UL 0UL then ConsolePl011 // "arm,pl011"
    elif hasCompat dtb node 14UL 0x6170706C652C7335UL 0x6C2D75617274UL 0UL then ConsoleAppleS5l // "apple,s5l-uart"
    elif hasCompat dtb node 17UL 0x71636F6D2C67656EUL 0x692D73652D756172UL 0x74UL then ConsoleQualcommGeni // "qcom,geni-se-uart"
    elif hasCompat dtb node 20UL 0x71636F6D2C67656EUL 0x692D64656275672DUL 0x75617274UL then ConsoleQualcommGeni // "qcom,geni-debug-uart"
    elif hasCompat dtb node 16UL 0x736E70732C64772DUL 0x6170622D75617274UL 0UL then ConsoleDw8250 // "snps,dw-apb-uart"
    elif hasCompat dtb node 8UL 0x6E73313635353061UL 0UL 0UL then ConsoleDw8250 // "ns16550a"
    elif hasCompat dtb node 7UL 0x6E733136353530UL 0UL 0UL then ConsoleDw8250 // "ns16550"
    elif hasCompat dtb node 20UL 0x726F636B63686970UL 0x2C726B333538382DUL 0x75617274UL then ConsoleDw8250 // "rockchip,rk3588-uart"
    else ConsoleNone

let private matchIrqCompat (dtb: uint64) (node: uint64) : uint64 =
    if hasCompat dtb node 10UL 0x61726D2C6769632DUL 0x7633UL 0UL then IrqGicV3 // "arm,gic-v3"
    elif hasCompat dtb node 11UL 0x61726D2C6769632DUL 0x343030UL 0UL then IrqGicV2 // "arm,gic-400"
    elif hasCompat dtb node 18UL 0x61726D2C636F7274UL 0x65782D6131352D67UL 0x6963UL then IrqGicV2 // "arm,cortex-a15-gic"
    elif hasCompat dtb node 9UL 0x6170706C652C6169UL 0x63UL 0UL then IrqAppleAic // "apple,aic"
    elif hasCompat dtb node 10UL 0x6170706C652C6169UL 0x6332UL 0UL then IrqAppleAic // "apple,aic2"
    else IrqNone

let private isPcieEcamNode (dtb: uint64) (node: uint64) : bool =
    hasCompat dtb node 21UL 0x7063692D686F7374UL 0x2D6563616D2D6765UL 0x6E65726963UL // "pci-host-ecam-generic"
    || hasCompat dtb node 20UL 0x726F636B63686970UL 0x2C726B333538382DUL 0x70636965UL // "rockchip,rk3588-pcie"
    || hasCompat dtb node 12UL 0x736E70732C64772DUL 0x70636965UL 0UL // "snps,dw-pcie"
    || hasCompat dtb node 17UL 0x6272636D2C62636DUL 0x323731322D706369UL 0x65UL // "brcm,bcm2712-pcie"
    || hasCompat dtb node 10UL 0x6170706C652C7063UL 0x6965UL 0UL // "apple,pcie"
    || hasCompat dtb node 16UL 0x6170706C652C7438UL 0x3130332D70636965UL 0UL // "apple,t8103-pcie"

let private isSimpleFbNode (dtb: uint64) (node: uint64) : bool =
    // "simple-framebuffer" = 18 bytes
    hasCompat dtb node 18UL 0x73696D706C652D66UL 0x72616D6562756666UL 0x6572UL

let private singleTextEnd (prop: uint64) : uint64 =
    if prop = 0UL then 0UL
    else
        let at = propData prop
        let stop = at + propLen prop
        let nul = nulAt at stop 255UL
        if nul > at && nul + 1UL = stop then nul else 0UL

/// Resolve `/chosen` `stdout-path` (supports nested paths and `/aliases`), or 0UL.
let private chosenConsoleNode (dtb: uint64) (bound: uint64) : uint64 =
    let root = rootNode dtb
    let limit = structEnd dtb
    let chosen = childNamed root limit 6UL 0x63686F73656EUL // "chosen"
    if chosen = 0UL then 0UL
    else
        let prop = propNamed dtb chosen 11UL 0x7374646F75742D70UL 0x617468UL // "stdout-path"
        let nul = singleTextEnd prop
        if nul = 0UL then 0UL
        else
            let at = propData prop
            let stop = findByte at nul 0x3AUL // ':'
            if readByte at = 0x2FUL then findNodeByPath dtb bound at (stop - at)
            else
                let aliases = childNamed root limit 7UL 0x616C6961736573UL // "aliases"
                if aliases = 0UL || stop = at then 0UL
                else
                    let alias = propSpelled dtb aliases at (stop - at)
                    let aliasEnd = singleTextEnd alias
                    if aliasEnd = 0UL then 0UL
                    else findNodeByPath dtb bound (propData alias) (aliasEnd - propData alias)

/// Linear scan over all nodes in the FDT for the first enabled node matching `selector`:
/// selector = 1: console, 2: irqchip, 3: PCIe host controller, 4: simple-framebuffer.
let private findFirstMatching (dtb: uint64) (selector: uint64) : uint64 =
    let limit = structEnd dtb
    let mutable p = structStart dtb
    let mutable found = 0UL
    while found = 0UL && p <> 0UL && p < limit do
        let tag = be32 p
        if tag = 1UL && readByte (p + 4UL) <> 0UL && nodeEnabled dtb p then
            let matched =
                if selector = 1UL then matchConsoleCompat dtb p <> ConsoleNone
                elif selector = 2UL then matchIrqCompat dtb p <> IrqNone
                elif selector = 3UL then isPcieEcamNode dtb p
                else isSimpleFbNode dtb p
            if matched then found <- p
        elif tag = 9UL then p <- limit
        if found = 0UL && p < limit then p <- tokenNext p limit
    found

let private resolveConsoleNode (dtb: uint64) (bound: uint64) : uint64 =
    let chosen = chosenConsoleNode dtb bound
    if chosen <> 0UL && nodeEnabled dtb chosen && matchConsoleCompat dtb chosen <> ConsoleNone then chosen
    else findFirstMatching dtb 1UL

/// Detected console HAL kind (`ConsolePl011`, `ConsoleAppleS5l`, `ConsoleQualcommGeni`, or `ConsoleNone`).
let detectConsoleKind (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then ConsoleNone
    else
        let node = resolveConsoleNode dtb bound
        if node = 0UL then ConsoleNone else matchConsoleCompat dtb node

/// CPU physical base of the detected console (translated through all ancestor `ranges`); 0UL on error.
let detectConsoleBase (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = resolveConsoleNode dtb bound
        if node = 0UL then 0UL
        else
            let addr = translateNodeRegBase dtb bound node 0UL
            if addr = Invalid then 0UL else addr

/// Byte size of the detected console register window; 0UL on error.
let detectConsoleSize (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = resolveConsoleNode dtb bound
        if node = 0UL then 0UL
        else
            let sz = translateNodeRegSize dtb bound node 0UL
            if sz = Invalid then 0UL else sz

/// Console input clock frequency in Hz (`clock-frequency` property), or 0UL if absent.
let detectConsoleClock (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = resolveConsoleNode dtb bound
        if node = 0UL then 0UL
        else
            let prop = propNamed dtb node 15UL 0x636C6F636B2D6672UL 0x657175656E6379UL // "clock-frequency"
            if prop = 0UL || propLen prop <> 4UL then 0UL
            else be32 (propData prop)

/// Console register stride shift (`reg-shift` property), defaulting to 2UL (32-bit MMIO).
let detectConsoleRegShift (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 2UL
    else
        let node = resolveConsoleNode dtb bound
        if node = 0UL then 2UL
        else
            let prop = propNamed dtb node 9UL 0x7265672D73686966UL 0x74UL // "reg-shift"
            if prop = 0UL || propLen prop <> 4UL then 2UL
            else
                let v = be32 (propData prop)
                if v <= 3UL then v else 2UL

/// Detected IRQ controller HAL kind (`IrqGicV2`, `IrqGicV3`, `IrqAppleAic`, or `IrqNone`).
let detectIrqChipKind (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then IrqNone
    else
        let node = findFirstMatching dtb 2UL
        if node = 0UL then IrqNone else matchIrqCompat dtb node

/// CPU physical base of the detected IRQ controller's primary register block (`reg[0]`); 0UL on error.
let detectIrqChipBase (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = findFirstMatching dtb 2UL
        if node = 0UL then 0UL
        else
            let addr = translateNodeRegBase dtb bound node 0UL
            if addr = Invalid then 0UL else addr

let detectIrqChipSize (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = findFirstMatching dtb 2UL
        if node = 0UL then 0UL
        else
            let sz = translateNodeRegSize dtb bound node 0UL
            if sz = Invalid then 0UL else sz

/// Secondary register block of the IRQ controller (GICv2 GICC or GICv3 GICR); 0UL if absent.
let detectIrqChipReg1Base (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = findFirstMatching dtb 2UL
        if node = 0UL then 0UL
        else
            let addr = translateNodeRegBase dtb bound node 1UL
            if addr = Invalid then 0UL else addr

let detectIrqChipReg1Size (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = findFirstMatching dtb 2UL
        if node = 0UL then 0UL
        else
            let sz = translateNodeRegSize dtb bound node 1UL
            if sz = Invalid then 0UL else sz

// ---- PCIe ECAM Host Discovery & PCIe 3-Cell `ranges` Translation ---------------

/// Translated CPU physical base of `pci-host-ecam-generic` ECAM config space; 0UL if absent.
let pcieEcamBase (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = findFirstMatching dtb 3UL
        if node = 0UL then 0UL
        else
            let addr = translateNodeRegBase dtb bound node 0UL
            if addr = Invalid then 0UL else addr

/// Byte size of the `pci-host-ecam-generic` ECAM config window; 0UL if absent.
let pcieEcamSize (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = findFirstMatching dtb 3UL
        if node = 0UL then 0UL
        else
            let sz = translateNodeRegSize dtb bound node 0UL
            if sz = Invalid then 0UL else sz

/// First bus number in `bus-range` (defaults to 0).
let pcieBusStart (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = findFirstMatching dtb 3UL
        if node = 0UL then 0UL
        else
            let prop = propNamed dtb node 9UL 0x6275732D72616E67UL 0x65UL // "bus-range"
            if prop = 0UL || propLen prop <> 8UL then 0UL
            else be32 (propData prop)

/// Last bus number in `bus-range` (defaults to 0 if absent).
let pcieBusEnd (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = findFirstMatching dtb 3UL
        if node = 0UL then 0UL
        else
            let prop = propNamed dtb node 9UL 0x6275732D72616E67UL 0x65UL // "bus-range"
            if prop = 0UL || propLen prop <> 8UL then 0UL
            else be32 (propData prop + 4UL)

/// Query a PCIe `ranges` entry matching `spaceCode` (`PciSpaceIo`, `PciSpaceMem32`, `PciSpaceMem64`).
/// `want`: 0UL = translated CPU physical base, 1UL = size, 2UL = PCI bus address.
let private pcieRangeQuery (dtb: uint64) (bound: uint64) (spaceCode: uint64) (want: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = findFirstMatching dtb 3UL
        if node = 0UL then 0UL
        else
            let parent = parentOf dtb node
            let childAc = nodeAddressCells dtb node
            let childSc = nodeSizeCells dtb node
            let parentAc = if parent <> 0UL then nodeAddressCells dtb parent else 0UL
            let ranges = propNamed dtb node 6UL 0x72616E676573UL 0UL // "ranges"
            if parent = 0UL || childAc <> 3UL || childSc = 0UL || parentAc = 0UL || ranges = 0UL then 0UL
            else
                let step = (childAc + parentAc + childSc) <<< 2
                let len = propLen ranges
                if step = 0UL || len = 0UL then 0UL
                else
                    let mutable left = len
                    while left >= step do
                        left <- left - step
                    if left <> 0UL then 0UL
                    else
                        let mutable p = propData ranges
                        let stop = p + len
                        let mutable result = 0UL
                        let mutable found = false
                        while not found && p < stop do
                            let physHi = be32 p
                            let code = (physHi >>> 24) &&& 3UL
                            if code = spaceCode then
                                let pciAddr = be64 (p + 4UL)
                                let rSize = readCells (p + ((childAc + parentAc) <<< 2)) childSc
                                let cpuAddr = translateFromBus dtb bound node physHi pciAddr rSize
                                if cpuAddr <> Invalid && rSize <> 0UL then
                                    result <- if want = 0UL then cpuAddr elif want = 1UL then rSize else pciAddr
                                    found <- true
                            p <- p + step
                        result

let pcieMmio32Base (dtb: uint64) (bound: uint64) : uint64 = pcieRangeQuery dtb bound PciSpaceMem32 0UL
let pcieMmio32Size (dtb: uint64) (bound: uint64) : uint64 = pcieRangeQuery dtb bound PciSpaceMem32 1UL
let pcieMmio32BusAddr (dtb: uint64) (bound: uint64) : uint64 = pcieRangeQuery dtb bound PciSpaceMem32 2UL
let pcieMmio64Base (dtb: uint64) (bound: uint64) : uint64 = pcieRangeQuery dtb bound PciSpaceMem64 0UL
let pcieMmio64Size (dtb: uint64) (bound: uint64) : uint64 = pcieRangeQuery dtb bound PciSpaceMem64 1UL
let pcieMmio64BusAddr (dtb: uint64) (bound: uint64) : uint64 = pcieRangeQuery dtb bound PciSpaceMem64 2UL
let pcieIoBase (dtb: uint64) (bound: uint64) : uint64 = pcieRangeQuery dtb bound PciSpaceIo 0UL
let pcieIoSize (dtb: uint64) (bound: uint64) : uint64 = pcieRangeQuery dtb bound PciSpaceIo 1UL

// ---- FDT `simple-framebuffer` Discovery (RK3588 / Pi 5 / U-Boot / UEFI GOP) ----

let private simpleFbU32 (dtb: uint64) (bound: uint64) (len: uint64) (w0: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = findFirstMatching dtb 4UL
        if node = 0UL then 0UL
        else
            let prop = propNamed dtb node len w0 0UL
            if prop = 0UL || propLen prop <> 4UL then 0UL
            else be32 (propData prop)

let simpleFbBase (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = findFirstMatching dtb 4UL
        if node = 0UL then 0UL
        else
            let addr = translateNodeRegBase dtb bound node 0UL
            if addr = Invalid then 0UL else addr

let simpleFbSize (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let node = findFirstMatching dtb 4UL
        if node = 0UL then 0UL
        else
            let sz = translateNodeRegSize dtb bound node 0UL
            if sz = Invalid then 0UL else sz

let simpleFbWidth (dtb: uint64) (bound: uint64) : uint64 = simpleFbU32 dtb bound 5UL 0x7769647468UL
let simpleFbHeight (dtb: uint64) (bound: uint64) : uint64 = simpleFbU32 dtb bound 6UL 0x686569676874UL
let simpleFbStride (dtb: uint64) (bound: uint64) : uint64 = simpleFbU32 dtb bound 6UL 0x737472696465UL

let simpleFbFormat (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then SimpleFbFmtNone
    else
        let node = findFirstMatching dtb 4UL
        if node = 0UL then SimpleFbFmtNone
        else
            let prop = propNamed dtb node 6UL 0x666F726D6174UL 0UL // "format"
            let nul = singleTextEnd prop
            if nul = 0UL then SimpleFbFmtNone
            else
                let at = propData prop
                let len = nul - at
                if textIs16 at len 8UL 0x7838723867386238UL 0UL || textIs16 at len 8UL 0x6138723867386238UL 0UL then
                    SimpleFbFmtXrgb8888 // "x8r8g8b8" / "a8r8g8b8"
                elif textIs16 at len 8UL 0x7838623867387238UL 0UL || textIs16 at len 8UL 0x6138623867387238UL 0UL then
                    SimpleFbFmtXbgr8888 // "x8b8g8r8" / "a8b8g8r8"
                elif textIs16 at len 6UL 0x723567366235UL 0UL then
                    SimpleFbFmtRgb565 // "r5g6b5"
                else SimpleFbFmtNone

// ---- Apple Silicon M1–M3 SoC Device Discovery (AICv2, DART, SART, ANS2, SMC, PMGR, spin-table) ----

let private findByPhandle (dtb: uint64) (targetPh: uint64) : uint64 =
    if targetPh = 0UL then 0UL
    else
        let limit = structEnd dtb
        let mutable p = structStart dtb
        let mutable found = 0UL
        while found = 0UL && p <> 0UL && p < limit do
            let tag = be32 p
            if tag = 1UL && readByte (p + 4UL) <> 0UL then
                let ph = propNamed dtb p 7UL 0x7068616E646C65UL 0UL // "phandle"
                if ph <> 0UL && propLen ph = 4UL && be32 (propData ph) = targetPh then
                    found <- p
            elif tag = 9UL then p <- limit
            if found = 0UL && p < limit then p <- tokenNext p limit
        found

let private findNodeCompat16 (dtb: uint64) (len: uint64) (w0: uint64) (w1: uint64) (w2: uint64) : uint64 =
    let limit = structEnd dtb
    let mutable p = structStart dtb
    let mutable found = 0UL
    while found = 0UL && p <> 0UL && p < limit do
        let tag = be32 p
        if tag = 1UL && readByte (p + 4UL) <> 0UL && nodeEnabled dtb p && hasCompat dtb p len w0 w1 w2 then
            found <- p
        elif tag = 9UL then p <- limit
        if found = 0UL && p < limit then p <- tokenNext p limit
    found

let private nodeRegBaseOrZero (dtb: uint64) (bound: uint64) (node: uint64) (idx: uint64) : uint64 =
    if node = 0UL then 0UL
    else
        let v = translateNodeRegBase dtb bound node idx
        if v = Invalid then 0UL else v

let private nodeRegSizeOrZero (dtb: uint64) (bound: uint64) (node: uint64) (idx: uint64) : uint64 =
    if node = 0UL then 0UL
    else
        let v = translateNodeRegSize dtb bound node idx
        if v = Invalid then 0UL else v

/// True if the FDT contains an Apple AICv2 (`apple,aic2`) interrupt controller (M2/M3).
let isAppleAicV2 (dtb: uint64) (bound: uint64) : bool =
    validBlob dtb bound && findNodeCompat16 dtb 10UL 0x6170706C652C6169UL 0x6332UL 0UL <> 0UL

let private findAppleDartNode (dtb: uint64) : uint64 =
    // "apple,t8110-dart" (16) or "apple,t8103-dart" (16)
    let n2 = findNodeCompat16 dtb 16UL 0x6170706C652C7438UL 0x3131302D64617274UL 0UL
    if n2 <> 0UL then n2
    else findNodeCompat16 dtb 16UL 0x6170706C652C7438UL 0x3130332D64617274UL 0UL

let isAppleDartT8110 (dtb: uint64) (bound: uint64) : bool =
    validBlob dtb bound && findNodeCompat16 dtb 16UL 0x6170706C652C7438UL 0x3131302D64617274UL 0UL <> 0UL

let appleDartBase (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegBaseOrZero dtb bound (findAppleDartNode dtb) 0UL

let appleDartSize (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegSizeOrZero dtb bound (findAppleDartNode dtb) 0UL

let private findAppleSartNode (dtb: uint64) : uint64 =
    // "apple,t6000-sart" (16) or "apple,t8103-sart" (16)
    let n3 = findNodeCompat16 dtb 16UL 0x6170706C652C7436UL 0x3030302D73617274UL 0UL
    if n3 <> 0UL then n3
    else findNodeCompat16 dtb 16UL 0x6170706C652C7438UL 0x3130332D73617274UL 0UL

let isAppleSartV3 (dtb: uint64) (bound: uint64) : bool =
    validBlob dtb bound && findNodeCompat16 dtb 16UL 0x6170706C652C7436UL 0x3030302D73617274UL 0UL <> 0UL

let appleSartBase (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegBaseOrZero dtb bound (findAppleSartNode dtb) 0UL

let appleSartSize (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegSizeOrZero dtb bound (findAppleSartNode dtb) 0UL

let private findAppleNvmeNode (dtb: uint64) : uint64 =
    // "apple,nvme-ans2" (15)
    findNodeCompat16 dtb 15UL 0x6170706C652C6E76UL 0x6D652D616E7332UL 0UL

let appleNvmeBase (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegBaseOrZero dtb bound (findAppleNvmeNode dtb) 0UL

let appleNvmeSize (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegSizeOrZero dtb bound (findAppleNvmeNode dtb) 0UL

let appleAnsCoprocBase (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegBaseOrZero dtb bound (findAppleNvmeNode dtb) 1UL

let appleAnsCoprocSize (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegSizeOrZero dtb bound (findAppleNvmeNode dtb) 1UL

let private nodeMboxPhandle (dtb: uint64) (node: uint64) : uint64 =
    if node = 0UL then 0UL
    else
        let p = propNamed dtb node 6UL 0x6D626F786573UL 0UL // "mboxes"
        if p = 0UL || propLen p < 4UL then 0UL else be32 (propData p)

let appleAnsMboxBase (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else nodeRegBaseOrZero dtb bound (findByPhandle dtb (nodeMboxPhandle dtb (findAppleNvmeNode dtb))) 0UL

let appleAnsMboxSize (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else nodeRegSizeOrZero dtb bound (findByPhandle dtb (nodeMboxPhandle dtb (findAppleNvmeNode dtb))) 0UL

let private findAppleSmcNode (dtb: uint64) : uint64 =
    // "apple,smc" (9)
    findNodeCompat16 dtb 9UL 0x6170706C652C736DUL 0x63UL 0UL

let appleSmcBase (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegBaseOrZero dtb bound (findAppleSmcNode dtb) 0UL

let appleSmcSize (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegSizeOrZero dtb bound (findAppleSmcNode dtb) 0UL

let appleSmcSramBase (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegBaseOrZero dtb bound (findAppleSmcNode dtb) 1UL

let appleSmcSramSize (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegSizeOrZero dtb bound (findAppleSmcNode dtb) 1UL

let appleSmcMboxBase (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else nodeRegBaseOrZero dtb bound (findByPhandle dtb (nodeMboxPhandle dtb (findAppleSmcNode dtb))) 0UL

let appleSmcMboxSize (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else nodeRegSizeOrZero dtb bound (findByPhandle dtb (nodeMboxPhandle dtb (findAppleSmcNode dtb))) 0UL

let private findApplePmgrNode (dtb: uint64) : uint64 =
    // "apple,pmgr" (10)
    findNodeCompat16 dtb 10UL 0x6170706C652C706DUL 0x6772UL 0UL

let applePmgrBase (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegBaseOrZero dtb bound (findApplePmgrNode dtb) 0UL

let applePmgrSize (dtb: uint64) (bound: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL else nodeRegSizeOrZero dtb bound (findApplePmgrNode dtb) 0UL

/// Read `cpu-release-addr` (64-bit) of the `cpuIndex`-th CPU under `/cpus` (for Apple spin-table SMP).
let cpuReleaseAddrAt (dtb: uint64) (bound: uint64) (cpuIndex: uint64) : uint64 =
    if not (validBlob dtb bound) then 0UL
    else
        let root = rootNode dtb
        let limit = structEnd dtb
        let cpus = childNamed root limit 4UL 0x63707573UL // "cpus"
        if cpus = 0UL then 0UL
        else
            let mutable p = tokenNext cpus limit
            let mutable depth = 1UL
            let mutable idx = 0UL
            let mutable found = 0UL
            while found = 0UL && p <> 0UL && p < limit && depth > 0UL do
                let tag = be32 p
                if tag = 1UL then
                    if depth = 1UL then
                        let dt = propNamed dtb p 11UL 0x6465766963655F74UL 0x797065UL // "device_type"
                        if dt <> 0UL && propLen dt = 4UL && be32 (propData dt) = 0x63707500UL then // "cpu\0"
                            if idx = cpuIndex then
                                // "cpu-release-addr" (16 bytes)
                                let ra = propNamed dtb p 16UL 0x6370752D72656C65UL 0x6173652D61646472UL
                                if ra <> 0UL && propLen ra = 8UL then found <- be64 (propData ra)
                            idx <- idx + 1UL
                    depth <- depth + 1UL
                elif tag = 2UL then depth <- depth - 1UL
                elif tag = 9UL then depth <- 0UL
                if found = 0UL && depth > 0UL then p <- tokenNext p limit
            found
