module ArmPlatform

// Firmware device tree (FDT v17) queries for the arm64 Linux boot protocol.
//
// Each public function takes the blob's physical address and `bound`, the number
// of readable bytes starting there (a length, not an end address). Indexes are
// zero-based. Nothing falls back to a well-known address.
//
// Errors return 0UL, except where 0UL is a valid answer. These return all ones
// (0xFFFFFFFFFFFFFFFFUL) instead:
//   reservationCount  0UL means nothing is reserved
//   initrdSize        0UL means there is no initrd
//   cpuMpidr          0UL is a valid CPU; also all ones for a bad index
// RAM and reservations may start at address 0, so check the size, not the base:
// a base is meaningful only if its size is valid and nonzero.
//
// Every query first validates the whole blob, then walks it with bounded linear
// passes. Internal "node" and "prop" values are addresses of FDT_BEGIN_NODE and
// FDT_PROP tokens; 0UL means none.
//
// Limits: blob 2 MiB (boot protocol), node names 255 bytes, property names 63,
// console paths 255. The property-name cap also bounds the string-table work,
// since many properties may share one long string.
//
// Memory ownership: the blob belongs to the caller. It must stay mapped and
// unchanged during a call; it is only read, and no pointer into it is kept.
// RAM extents are what firmware describes, not free memory. Before allocating, the
// caller must exclude the kernel image (not reported here), this blob (dtbSize),
// every reservation and the initrd. Extents and reservations may overlap and are
// not sorted.
//
// Freestanding subset: uint64/bool scalars, while/if, literal shifts and direct
// calls only. No heap, strings, globals or runtime support.

// ---- raw reads --------------------------------------------------------------

/// The only memory access in this file.
let private readByte (addr: uint64) : uint64 =
    uint64 (Addr.kRd8 (Addr.kptrOf (int64 addr)) 0<bytes>)

let private be32 (at: uint64) : uint64 =
    (readByte at <<< 24) ||| (readByte (at + 1UL) <<< 16)
    ||| (readByte (at + 2UL) <<< 8) ||| readByte (at + 3UL)

let private be64 (at: uint64) : uint64 =
    (be32 at <<< 32) ||| be32 (at + 4UL)

/// A one- or two-cell big-endian number.
let private readCells (at: uint64) (cells: uint64) : uint64 =
    if cells = 1UL then be32 at else be64 at

// ---- text -------------------------------------------------------------------

/// Address of the NUL ending the string at `at`; 0UL if it is not found before
/// `limit` or the string is longer than `cap` bytes.
let private nulAt (at: uint64) (limit: uint64) (cap: uint64) : uint64 =
    if at >= limit then 0UL
    else
        let mutable stop = limit
        if limit - at > cap + 1UL then stop <- at + cap + 1UL
        let mutable p = at
        while p < stop && readByte p <> 0UL do
            p <- p + 1UL
        if p < stop then p else 0UL

/// Exact comparison with a known ASCII name of `want` <= 16 bytes. `first` packs
/// its first eight bytes and `rest` the others, big-endian and right-aligned.
let private textIs (at: uint64) (len: uint64) (want: uint64) (first: uint64) (rest: uint64) : bool =
    if len <> want then false
    else
        let mutable a = 0UL
        let mutable b = 0UL
        let mutable i = 0UL
        while i < len do
            if i < 8UL then a <- (a <<< 8) ||| readByte (at + i)
            else b <- (b <<< 8) ||| readByte (at + i)
            i <- i + 1UL
        a = first && b = rest

let private sameBytes (a: uint64) (b: uint64) (len: uint64) : bool =
    let mutable i = 0UL
    while i < len && readByte (a + i) = readByte (b + i) do
        i <- i + 1UL
    i = len

/// Address of the first `byte` in [at, stop), or `stop`.
let private findByte (at: uint64) (stop: uint64) (byte: uint64) : uint64 =
    let mutable p = at
    while p < stop && readByte p <> byte do
        p <- p + 1UL
    p

// ---- blocks and tokens --------------------------------------------------------
// Header fields: 0 magic, 4 totalsize, 8 off_dt_struct, 12 off_dt_strings,
// 16 off_mem_rsvmap, 20 version, 24 last_comp_version, 32 size_dt_strings,
// 36 size_dt_struct. The helpers below need a header accepted by headerValid.

let private structStart (dtb: uint64) : uint64 = dtb + be32 (dtb + 8UL)
let private structEnd (dtb: uint64) : uint64 = structStart dtb + be32 (dtb + 36UL)
let private stringsStart (dtb: uint64) : uint64 = dtb + be32 (dtb + 12UL)
let private stringsEnd (dtb: uint64) : uint64 = stringsStart dtb + be32 (dtb + 32UL)

/// The blob is 8-byte aligned, so aligning addresses also aligns offsets.
let private align4 (at: uint64) : uint64 = (at + 3UL) &&& 0xFFFFFFFFFFFFFFFCUL

/// Address just past the token at `at`, including payload and padding; 0UL if it
/// is unknown or does not fit below `limit`. Both addresses are 4-byte aligned.
/// Padding contents are ignored: libfdt does not always clear them.
/// Tags: 1 BEGIN_NODE, 2 END_NODE, 3 PROP, 4 NOP, 9 END.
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

// ---- validation ---------------------------------------------------------------

/// Byte size of the reserve map at offset `off`, including its zero terminator;
/// 0UL if it is unterminated or an entry wraps the address space.
let private reserveSize (dtb: uint64) (off: uint64) (total: uint64) : uint64 =
    let mutable p = off
    let mutable size = 0UL
    let mutable go = true
    while go do
        if p > total || total - p < 16UL then go <- false
        else
            let start = be64 (dtb + p)
            let len = be64 (dtb + p + 8UL)
            p <- p + 16UL
            if start = 0UL && len = 0UL then
                size <- p - off
                go <- false
            elif start > 0xFFFFFFFFFFFFFFFFUL - len then go <- false
    size

/// A block lies after the 40-byte header and inside the blob.
let private blockFits (off: uint64) (size: uint64) (total: uint64) : bool =
    off >= 40UL && off <= total && size <= total - off

let private disjoint (a: uint64) (aSize: uint64) (b: uint64) (bSize: uint64) : bool =
    a + aSize <= b || b + bSize <= a

let private headerValid (dtb: uint64) (bound: uint64) : bool =
    if dtb = 0UL || (dtb &&& 7UL) <> 0UL then false
    elif bound < 40UL || bound > 0xFFFFFFFFFFFFFFFFUL - dtb then false
    elif be32 dtb <> 0xD00DFEEDUL then false
    else
        let total = be32 (dtb + 4UL)
        let version = be32 (dtb + 20UL)
        let compatible = be32 (dtb + 24UL)
        if total < 40UL || total > 0x200000UL || total > bound then false
        // Newer versions are readable when they declare v16/v17 compatibility.
        elif version < 17UL || compatible < 16UL || compatible > 17UL then false
        else
            let tree = be32 (dtb + 8UL)
            let treeSize = be32 (dtb + 36UL)
            let names = be32 (dtb + 12UL)
            let namesSize = be32 (dtb + 32UL)
            let reserve = be32 (dtb + 16UL)
            if not (blockFits tree treeSize total) then false
            elif not (blockFits names namesSize total) then false
            elif not (blockFits reserve 16UL total) then false
            elif ((tree ||| treeSize) &&& 3UL) <> 0UL || (reserve &&& 7UL) <> 0UL then false
            else
                let reserved = reserveSize dtb reserve total
                reserved <> 0UL
                && disjoint tree treeSize names namesSize
                && disjoint reserve reserved tree treeSize
                && disjoint reserve reserved names namesSize

/// The name of the property at `prop` is a nonempty string-table entry.
let private propNameValid (dtb: uint64) (prop: uint64) : bool =
    let off = be32 (prop + 8UL)
    if off >= be32 (dtb + 32UL) then false
    else
        let name = stringsStart dtb + off
        nulAt name (stringsEnd dtb) 63UL > name

/// Check every token: one unnamed root, balanced named nodes, properties before
/// child nodes, and FDT_END exactly at the end of the block.
let private treeValid (dtb: uint64) : bool =
    let limit = structEnd dtb
    let mutable p = structStart dtb
    let mutable depth = 0UL
    let mutable rootSeen = false
    let mutable propsAllowed = false
    let mutable ended = false
    let mutable ok = true
    while ok && not ended do
        let next = tokenNext p limit
        if next = 0UL then ok <- false
        else
            let tag = be32 p
            if tag = 1UL then
                let unnamed = readByte (p + 4UL) = 0UL
                // Only the root is unnamed, and there is only one.
                if depth = 0UL then ok <- unnamed && not rootSeen
                else ok <- not unnamed
                rootSeen <- true
                propsAllowed <- true
                depth <- depth + 1UL
            elif tag = 2UL then
                propsAllowed <- false
                if depth = 0UL then ok <- false else depth <- depth - 1UL
            elif tag = 3UL then
                ok <- propsAllowed && propNameValid dtb p
            elif tag = 9UL then
                ended <- true
                ok <- rootSeen && depth = 0UL && next = limit
            p <- next
    ok

let private blobValid (dtb: uint64) (bound: uint64) : bool =
    headerValid dtb bound && treeValid dtb

// ---- nodes and properties (validated blobs only) --------------------------------

/// Skip properties and NOPs from `at`; the node that follows, if any.
let private nodeFrom (at: uint64) (limit: uint64) : uint64 =
    let mutable p = at
    while p <> 0UL && (be32 p = 3UL || be32 p = 4UL) do
        p <- tokenNext p limit
    if p <> 0UL && be32 p = 1UL then p else 0UL

let private rootNode (dtb: uint64) : uint64 =
    nodeFrom (structStart dtb) (structEnd dtb)

let private firstChild (node: uint64) (limit: uint64) : uint64 =
    nodeFrom (tokenNext node limit) limit

/// Skips the node's subtree, so visiting all siblings is one linear pass.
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

/// Direct child with a known name (see textIs).
let private childNamed (parent: uint64) (limit: uint64) (len: uint64) (first: uint64) : uint64 =
    let mutable node = firstChild parent limit
    let mutable found = 0UL
    while found = 0UL && node <> 0UL do
        let name = node + 4UL
        if textIs name (nulAt name limit 255UL - name) len first 0UL then found <- node
        else node <- nextSibling node limit
    found

/// Direct child whose full name, unit address included, equals `len` bytes at `at`.
let private childSpelled (parent: uint64) (limit: uint64) (at: uint64) (len: uint64) : uint64 =
    let mutable node = firstChild parent limit
    let mutable found = 0UL
    while found = 0UL && node <> 0UL do
        let name = node + 4UL
        if nulAt name limit 255UL - name = len && sameBytes name at len then found <- node
        else node <- nextSibling node limit
    found

/// The property or NOP at or after `at` that is a property; 0UL at the end of
/// the node's property list.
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

/// Property of `node` with a known name (see textIs).
let private propNamed (dtb: uint64) (node: uint64) (len: uint64) (first: uint64) (rest: uint64) : uint64 =
    let limit = structEnd dtb
    let mutable prop = propFrom (tokenNext node limit) limit
    let mutable found = 0UL
    while found = 0UL && prop <> 0UL do
        if textIs (propName dtb prop) (propNameLen dtb prop) len first rest then found <- prop
        else prop <- propFrom (tokenNext prop limit) limit
    found

/// Property of `node` whose name equals `len` bytes at `at`.
let private propSpelled (dtb: uint64) (node: uint64) (at: uint64) (len: uint64) : uint64 =
    let limit = structEnd dtb
    let mutable prop = propFrom (tokenNext node limit) limit
    let mutable found = 0UL
    while found = 0UL && prop <> 0UL do
        if propNameLen dtb prop = len && sameBytes (propName dtb prop) at len then found <- prop
        else prop <- propFrom (tokenNext prop limit) limit
    found

/// The value is exactly one NUL-terminated known string of <= 8 bytes.
let private valueIs (prop: uint64) (len: uint64) (first: uint64) : bool =
    propLen prop = len + 1UL
    && textIs (propData prop) len len first 0UL
    && readByte (propData prop + len) = 0UL

/// No status means enabled; anything but "okay" or "ok" means disabled.
let private enabled (dtb: uint64) (node: uint64) : bool =
    let status = propNamed dtb node 6UL 0x737461747573UL 0UL // "status"
    status = 0UL
    || valueIs status 4UL 0x6F6B6179UL // "okay"
    || valueIs status 2UL 0x6F6BUL // "ok"

/// Enabled node whose device_type is a known name.
let private isDevice (dtb: uint64) (node: uint64) (len: uint64) (first: uint64) : bool =
    let kind = propNamed dtb node 11UL 0x6465766963655F74UL 0x797065UL // "device_t" "ype"
    kind <> 0UL && valueIs kind len first && enabled dtb node

// ---- reg ------------------------------------------------------------------------
// Only direct children of the root are used, so reg values are CPU physical
// addresses and no bus "ranges" translation applies.

/// Validated cell count, 1 or 2; 0UL otherwise. The root must state its cell
/// counts, so a missing property is an error rather than a default.
let private cellCount (prop: uint64) : uint64 =
    if prop = 0UL || propLen prop <> 4UL then 0UL
    else
        let cells = be32 (propData prop)
        if cells = 1UL || cells = 2UL then cells else 0UL

let private addressCells (dtb: uint64) : uint64 =
    // "#address" "-cells"
    cellCount (propNamed dtb (rootNode dtb) 14UL 0x2361646472657373UL 0x2D63656C6C73UL)

let private sizeCells (dtb: uint64) : uint64 =
    // "#size-ce" "lls"
    cellCount (propNamed dtb (rootNode dtb) 11UL 0x2373697A652D6365UL 0x6C6C73UL)

/// The node's reg property if it holds one or more whole entries and none of
/// them reaches past the last 64-bit address; 0UL otherwise.
let private validReg (dtb: uint64) (node: uint64) (ac: uint64) (sc: uint64) : uint64 =
    let reg = propNamed dtb node 3UL 0x726567UL 0UL // "reg"
    if reg = 0UL || ac = 0UL || sc = 0UL then 0UL
    else
        let step = (ac + sc) <<< 2
        let mutable p = propData reg
        let mutable left = propLen reg
        let mutable ok = left <> 0UL
        while ok && left <> 0UL do
            if left < step then ok <- false
            else
                let start = readCells p ac
                let size = readCells (p + (ac <<< 2)) sc
                if start > 0xFFFFFFFFFFFFFFFFUL - size then ok <- false
                p <- p + step
                left <- left - step
        if ok then reg else 0UL

let private entryBase (dtb: uint64) (entry: uint64) : uint64 =
    if entry = 0UL then 0UL else readCells entry (addressCells dtb)

/// Nonzero for every accepted entry, including one based at address 0.
let private entrySize (dtb: uint64) (entry: uint64) : uint64 =
    if entry = 0UL then 0UL
    else readCells (entry + (addressCells dtb <<< 2)) (sizeCells dtb)

// ---- RAM ------------------------------------------------------------------------

/// Total size of a valid blob in bytes; 0UL on error.
let dtbSize (dtb: uint64) (bound: uint64) : uint64 =
    if blobValid dtb bound then be32 (dtb + 4UL) else 0UL

/// Whether a /reserved-memory child applies: 1UL if so, 0UL if it is explicitly
/// "disabled". All ones if reg or status is repeated or status has any other
/// value, since ignoring such a node could free memory that is in use.
let private reservedState (dtb: uint64) (node: uint64) : uint64 =
    let limit = structEnd dtb
    let mutable prop = propFrom (tokenNext node limit) limit
    let mutable regs = 0UL
    let mutable statuses = 0UL
    let mutable state = 1UL
    while prop <> 0UL do
        let name = propName dtb prop
        let len = propNameLen dtb prop
        if textIs name len 3UL 0x726567UL 0UL then regs <- regs + 1UL // "reg"
        elif textIs name len 6UL 0x737461747573UL 0UL then // "status"
            statuses <- statuses + 1UL
            if valueIs prop 8UL 0x64697361626C6564UL then state <- 0UL // "disabled"
            elif not (valueIs prop 4UL 0x6F6B6179UL || valueIs prop 2UL 0x6F6BUL) then // "okay" "ok"
                state <- 0xFFFFFFFFFFFFFFFFUL
        prop <- propFrom (tokenNext prop limit) limit
    if regs > 1UL || statuses > 1UL then 0xFFFFFFFFFFFFFFFFUL else state

/// Walk the nonempty reg entries, in tree order, of the enabled children of
/// `parent`, using the root's cell counts. With `ramOnly` these are the memory
/// nodes; otherwise `parent` is /reserved-memory and reservedState decides.
/// Returns their number if `counting`, else the address of entry `index` or 0UL.
/// A missing or bad reg, or an ambiguous reservation, returns all ones.
let private extentScan (dtb: uint64) (parent: uint64) (ramOnly: bool) (index: uint64) (counting: bool) : uint64 =
    let limit = structEnd dtb
    let ac = addressCells dtb
    let sc = sizeCells dtb
    let step = (ac + sc) <<< 2
    let mutable node = firstChild parent limit
    let mutable seen = 0UL
    let mutable found = 0UL
    let mutable ok = true
    while ok && node <> 0UL do
        let mutable state = 0UL
        if not ramOnly then state <- reservedState dtb node
        elif isDevice dtb node 6UL 0x6D656D6F7279UL then state <- 1UL // "memory"
        if state = 0xFFFFFFFFFFFFFFFFUL then ok <- false
        elif state = 1UL then
            let reg = validReg dtb node ac sc
            if reg = 0UL then ok <- false
            else
                let stop = propData reg + propLen reg
                let mutable p = propData reg
                while p < stop do
                    if readCells (p + (ac <<< 2)) sc <> 0UL then
                        if seen = index then found <- p
                        seen <- seen + 1UL
                    p <- p + step
        node <- nextSibling node limit
    if not ok then 0xFFFFFFFFFFFFFFFFUL
    elif counting then seen
    else found

/// extentScan over RAM, with 0UL for every error.
let private ramScan (dtb: uint64) (bound: uint64) (index: uint64) (counting: bool) : uint64 =
    if not (blobValid dtb bound) then 0UL
    else
        let result = extentScan dtb (rootNode dtb) true index counting
        if result = 0xFFFFFFFFFFFFFFFFUL then 0UL else result

/// Number of nonempty RAM extents; 0UL on error or if there are none.
let ramCount (dtb: uint64) (bound: uint64) : uint64 =
    ramScan dtb bound 0UL true

/// Physical base of RAM extent `index`; meaningful only if its size is nonzero.
let ramBaseAt (dtb: uint64) (bound: uint64) (index: uint64) : uint64 =
    entryBase dtb (ramScan dtb bound index false)

/// Byte size of RAM extent `index`; 0UL on error or if out of range.
let ramSizeAt (dtb: uint64) (bound: uint64) (index: uint64) : uint64 =
    entrySize dtb (ramScan dtb bound index false)

// ---- reservations ---------------------------------------------------------------

/// /reserved-memory has the root's cell counts and an empty "ranges", so its
/// children's regs are CPU physical addresses in the root's format.
let private reservedNodeValid (dtb: uint64) (node: uint64) : bool =
    let ac = cellCount (propNamed dtb node 14UL 0x2361646472657373UL 0x2D63656C6C73UL) // "#address" "-cells"
    let sc = cellCount (propNamed dtb node 11UL 0x2373697A652D6365UL 0x6C6C73UL) // "#size-ce" "lls"
    let ranges = propNamed dtb node 6UL 0x72616E676573UL 0UL // "ranges"
    ac <> 0UL && ac = addressCells dtb
    && sc <> 0UL && sc = sizeCells dtb
    && ranges <> 0UL && propLen ranges = 0UL

/// The /reserved-memory node; 0UL if absent, all ones if invalid or duplicated.
let private reservedNode (dtb: uint64) : uint64 =
    let limit = structEnd dtb
    let mutable node = firstChild (rootNode dtb) limit
    let mutable found = 0UL
    while node <> 0UL do
        let name = node + 4UL
        // "reserved" "-memory"
        if textIs name (nulAt name limit 255UL - name) 15UL 0x7265736572766564UL 0x2D6D656D6F7279UL then
            if found = 0UL && reservedNodeValid dtb node then found <- node
            else found <- 0xFFFFFFFFFFFFFFFFUL
        node <- nextSibling node limit
    found

/// Walk the nonempty reserve map records, then the /reserved-memory extents.
/// Returns their number if `counting` (all ones on error), else the address of
/// record or reg entry `index` (0UL on error or if out of range).
let private reservationScan (dtb: uint64) (bound: uint64) (index: uint64) (counting: bool) : uint64 =
    let mutable bad = 0UL
    if counting then bad <- 0xFFFFFFFFFFFFFFFFUL
    if not (blobValid dtb bound) then bad
    else
        // headerValid has checked the terminator and that no record wraps.
        let mutable p = dtb + be32 (dtb + 16UL)
        let mutable seen = 0UL
        let mutable found = 0UL
        while be64 p <> 0UL || be64 (p + 8UL) <> 0UL do
            if be64 (p + 8UL) <> 0UL then
                if seen = index then found <- p
                seen <- seen + 1UL
            p <- p + 16UL
        // The tree is checked even if the record was found in the map. In that
        // case index - seen wraps and matches no tree entry.
        let node = reservedNode dtb
        let mutable tree = node
        if node <> 0UL && node <> 0xFFFFFFFFFFFFFFFFUL then
            tree <- extentScan dtb node false (index - seen) counting
        if tree = 0xFFFFFFFFFFFFFFFFUL then bad
        elif counting then seen + tree
        elif found <> 0UL then found
        else tree

/// A reservation found in the tree has root-sized cells; a map record has 64-bit
/// fields.
let private inTree (dtb: uint64) (entry: uint64) : bool =
    entry >= structStart dtb && entry < structEnd dtb

/// Number of nonempty reservations: reserve map records, then enabled static
/// /reserved-memory extents. All ones if the blob is invalid or any reservation
/// is unsupported (such as a dynamic one, without reg); no RAM is then known free.
let reservationCount (dtb: uint64) (bound: uint64) : uint64 =
    reservationScan dtb bound 0UL true

/// Physical base of reservation `index`; meaningful only if its size is nonzero.
let reservationBase (dtb: uint64) (bound: uint64) (index: uint64) : uint64 =
    let entry = reservationScan dtb bound index false
    if entry = 0UL then 0UL
    elif inTree dtb entry then entryBase dtb entry
    else be64 entry

/// Byte size of reservation `index`; 0UL on error or if out of range.
let reservationSize (dtb: uint64) (bound: uint64) (index: uint64) : uint64 =
    let entry = reservationScan dtb bound index false
    if entry = 0UL then 0UL
    elif inTree dtb entry then entrySize dtb entry
    else be64 (entry + 8UL)

// ---- initrd ---------------------------------------------------------------------

/// Size or base of [linux,initrd-start, linux,initrd-end) in /chosen. Both are 0UL
/// if both properties are absent. On error, including an empty range or a repeated
/// /chosen or property, the size is all ones and the base 0UL.
let private initrdQuery (dtb: uint64) (bound: uint64) (wantSize: bool) : uint64 =
    let mutable bad = 0UL
    if wantSize then bad <- 0xFFFFFFFFFFFFFFFFUL
    if not (blobValid dtb bound) then bad
    else
        let limit = structEnd dtb
        let mutable unique = true
        let mutable chosen = 0UL
        let mutable node = firstChild (rootNode dtb) limit
        while node <> 0UL do
            let name = node + 4UL
            if textIs name (nulAt name limit 255UL - name) 6UL 0x63686F73656EUL 0UL then // "chosen"
                if chosen <> 0UL then unique <- false
                chosen <- node
            node <- nextSibling node limit
        let mutable prop = 0UL
        if chosen <> 0UL then prop <- propFrom (tokenNext chosen limit) limit
        let mutable first = 0UL
        let mutable last = 0UL
        while prop <> 0UL do
            let name = propName dtb prop
            let len = propNameLen dtb prop
            // "linux,in" "itrd-sta" "rt": 18 bytes, so compared in two parts.
            if len = 18UL
               && textIs name 16UL 16UL 0x6C696E75782C696EUL 0x697472642D737461UL
               && textIs (name + 16UL) 2UL 2UL 0x7274UL 0UL then
                if first <> 0UL then unique <- false
                first <- prop
            // "linux,in" "itrd-end"
            elif textIs name len 16UL 0x6C696E75782C696EUL 0x697472642D656E64UL then
                if last <> 0UL then unique <- false
                last <- prop
            prop <- propFrom (tokenNext prop limit) limit
        if not unique then bad
        elif first = 0UL && last = 0UL then 0UL
        elif first = 0UL || last = 0UL then bad
        else
            let len = propLen first
            if len <> propLen last || (len <> 4UL && len <> 8UL) then bad
            else
                let start = readCells (propData first) (len >>> 2)
                let stop = readCells (propData last) (len >>> 2)
                if stop <= start then bad
                elif wantSize then stop - start
                else start

/// Physical base of the initrd; meaningful only if initrdSize is neither 0UL nor
/// all ones.
let initrdBase (dtb: uint64) (bound: uint64) : uint64 =
    initrdQuery dtb bound false

/// Byte size of the initrd; 0UL if absent, all ones on error or if empty.
let initrdSize (dtb: uint64) (bound: uint64) : uint64 =
    initrdQuery dtb bound true

// ---- bootargs -------------------------------------------------------------------
// The root's /chosen bootargs must be exactly one NUL-terminated string. Tokens
// are separated by ASCII whitespace. Quotes and backslashes anywhere reject the
// whole line, since another parser could split it differently.

/// Nonzero token from the only rbt.blk_fixture=<exactly 16 hex digits, no 0x>.
/// 0UL if the key is absent, repeated, malformed, zero or after a "--" token, or
/// if the root has several /chosen nodes or /chosen several bootargs.
let blkFixture (dtb: uint64) (bound: uint64) : uint64 =
    if not (blobValid dtb bound) then 0UL
    else
        let limit = structEnd dtb
        let mutable unique = true
        let mutable chosen = 0UL
        let mutable node = firstChild (rootNode dtb) limit
        while node <> 0UL do
            let name = node + 4UL
            if textIs name (nulAt name limit 255UL - name) 6UL 0x63686F73656EUL 0UL then // "chosen"
                if chosen <> 0UL then unique <- false
                chosen <- node
            node <- nextSibling node limit
        let mutable prop = 0UL
        let mutable next = 0UL
        if chosen <> 0UL then next <- propFrom (tokenNext chosen limit) limit
        while next <> 0UL do
            if textIs (propName dtb next) (propNameLen dtb next) 8UL 0x626F6F7461726773UL 0UL then // "bootargs"
                if prop <> 0UL then unique <- false
                prop <- next
            next <- propFrom (tokenNext next limit) limit
        let mutable p = 0UL
        let mutable nul = 0UL
        if prop <> 0UL then
            p <- propData prop
            let stop = p + propLen prop
            nul <- nulAt p stop 0x200000UL
            if nul + 1UL <> stop then nul <- 0UL
        let mutable ok = unique && nul <> 0UL
        let mutable separated = false
        let mutable token = 0UL
        let mutable inWord = false
        let mutable i = 0UL
        while ok && p < nul do
            let start = p
            inWord <- true
            while inWord && p < nul do
                let c = readByte p
                if c = 0x20UL || (c >= 9UL && c <= 13UL) then inWord <- false
                else
                    if c = 0x22UL || c = 0x27UL || c = 0x5CUL then ok <- false // " ' \
                    p <- p + 1UL
            let len = p - start
            if textIs start len 2UL 0x2D2DUL 0UL then separated <- true // "--"
            elif len >= 15UL
                 && textIs start 15UL 15UL 0x7262742E626C6B5FUL 0x66697874757265UL // "rbt.blk_" "fixture"
                 && (len = 15UL || readByte (start + 15UL) = 0x3DUL) then // '='
                if separated || token <> 0UL || len <> 32UL then ok <- false
                else
                    i <- 16UL
                    while i < 32UL do
                        let c = readByte (start + i)
                        let lower = c ||| 0x20UL
                        if c >= 0x30UL && c <= 0x39UL then token <- (token <<< 4) ||| (c - 0x30UL)
                        elif lower >= 0x61UL && lower <= 0x66UL then token <- (token <<< 4) ||| (lower - 0x57UL)
                        else ok <- false
                        i <- i + 1UL
                    if token = 0UL then ok <- false
            p <- p + 1UL // the separator, or past the NUL
        if ok then token else 0UL

/// Parse `rbt.desktop=1` (interactive) or `rbt.desktop=2` (interactive + serial QA exit) from `/chosen/bootargs`.
/// Returns 0UL when absent or invalid.
let desktopMode (dtb: uint64) (bound: uint64) : uint64 =
    if not (blobValid dtb bound) then 0UL
    else
        let limit = structEnd dtb
        let mutable chosen = 0UL
        let mutable node = firstChild (rootNode dtb) limit
        while node <> 0UL && chosen = 0UL do
            let name = node + 4UL
            if textIs name (nulAt name limit 255UL - name) 6UL 0x63686F73656EUL 0UL then // "chosen"
                chosen <- node
            node <- nextSibling node limit
        let mutable prop = 0UL
        if chosen <> 0UL then
            prop <- propNamed dtb chosen 8UL 0x626F6F7461726773UL 0UL // "bootargs"
        if prop = 0UL then 0UL
        else
            let mutable p = propData prop
            let stop = p + propLen prop
            let nul = nulAt p stop 0x200000UL
            if nul = 0UL then 0UL
            else
                let mutable mode = 0UL
                while p < nul && mode = 0UL do
                    let start = p
                    let mutable inWord = true
                    while inWord && p < nul do
                        let c = readByte p
                        if c = 0x20UL || (c >= 9UL && c <= 13UL) then inWord <- false
                        else p <- p + 1UL
                    let len = p - start
                    // "rbt.desk" = 0x7262742E6465736B, "top=1" = 0x746F703D31, "top=2" = 0x746F703D32
                    // "rbt.hv=1" = 0x7262742E68763D31
                    if len = 13UL && textIs start 13UL 13UL 0x7262742E6465736BUL 0x746F703D31UL then
                        mode <- 1UL
                    elif len = 13UL && textIs start 13UL 13UL 0x7262742E6465736BUL 0x746F703D32UL then
                        mode <- 2UL
                    elif len = 8UL && textIs start 8UL 8UL 0x7262742E68763D31UL 0UL then
                        mode <- 3UL
                    p <- p + 1UL
                mode

// ---- console -------------------------------------------------------------------

/// End (the NUL) of a property holding exactly one nonempty string; else 0UL.
let private singleTextEnd (prop: uint64) : uint64 =
    if prop = 0UL then 0UL
    else
        let at = propData prop
        let stop = at + propLen prop
        let nul = nulAt at stop 255UL
        if nul > at && nul + 1UL = stop then nul else 0UL

/// Root child named by the absolute path in [at, stop). Nested paths are
/// rejected: their reg would need bus translation.
let private nodeAtPath (dtb: uint64) (at: uint64) (stop: uint64) : uint64 =
    if at >= stop || readByte at <> 0x2FUL then 0UL // '/'
    else
        let name = at + 1UL
        if name = stop || findByte name stop 0x2FUL <> stop then 0UL
        else childSpelled (rootNode dtb) (structEnd dtb) name (stop - name)

/// Node selected by /chosen stdout-path: an absolute path or an /aliases name,
/// optionally followed by ":options".
let private consoleNode (dtb: uint64) : uint64 =
    let root = rootNode dtb
    let limit = structEnd dtb
    let chosen = childNamed root limit 6UL 0x63686F73656EUL // "chosen"
    if chosen = 0UL then 0UL
    else
        let prop = propNamed dtb chosen 11UL 0x7374646F75742D70UL 0x617468UL // "stdout-p" "ath"
        let nul = singleTextEnd prop
        if nul = 0UL then 0UL
        else
            let at = propData prop
            let stop = findByte at nul 0x3AUL // ':'
            if readByte at = 0x2FUL then nodeAtPath dtb at stop
            else
                let aliases = childNamed root limit 7UL 0x616C6961736573UL // "aliases"
                if aliases = 0UL || stop = at then 0UL
                else
                    let alias = propSpelled dtb aliases at (stop - at)
                    let aliasEnd = singleTextEnd alias
                    if aliasEnd = 0UL then 0UL else nodeAtPath dtb (propData alias) aliasEnd

/// A known name (see textIs) is one of the strings in the node's compatible list.
/// An unterminated list is rejected even if an earlier string matched.
let private isCompatible (dtb: uint64) (node: uint64) (len: uint64) (first: uint64) (rest: uint64) : bool =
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
                if textIs p (nul - p) len first rest then found <- true
                p <- nul + 1UL
        ok && found

let private isPl011 (dtb: uint64) (node: uint64) : bool =
    isCompatible dtb node 9UL 0x61726D2C706C3031UL 0x31UL // "arm,pl01" "1"

/// First reg entry (the register window) of the selected, enabled PL011. The base
/// must be nonzero and 4-byte aligned, and the window must cover DR (0x00) through
/// the end of FR (0x18, 4 bytes). validReg rejects windows that wrap.
let private uartEntry (dtb: uint64) (bound: uint64) : uint64 =
    if not (blobValid dtb bound) then 0UL
    else
        let node = consoleNode dtb
        if node = 0UL then 0UL
        elif not (enabled dtb node && isPl011 dtb node) then 0UL
        else
            let ac = addressCells dtb
            let sc = sizeCells dtb
            let reg = validReg dtb node ac sc
            if reg = 0UL then 0UL
            else
                let entry = propData reg
                let start = readCells entry ac
                let size = readCells (entry + (ac <<< 2)) sc
                if start = 0UL || (start &&& 3UL) <> 0UL || size < 0x1CUL then 0UL
                else entry

// ---- public API -----------------------------------------------------------------

/// Physical base of the PL011 selected by /chosen stdout-path.
let uartBase (dtb: uint64) (bound: uint64) : uint64 =
    entryBase dtb (uartEntry dtb bound)

/// Byte size of that PL011's register window.
let uartSize (dtb: uint64) (bound: uint64) : uint64 =
    entrySize dtb (uartEntry dtb bound)

/// Physical base of the first RAM extent (see memory ownership above). Zero is a
/// valid base when ramSize is nonzero.
let ramBase (dtb: uint64) (bound: uint64) : uint64 =
    ramBaseAt dtb bound 0UL

/// Byte size of the first RAM extent; 0UL only on error.
let ramSize (dtb: uint64) (bound: uint64) : uint64 =
    ramSizeAt dtb bound 0UL

/// Number of enabled CPUs. Only direct children of /cpus count, which leaves out
/// everything below cpu-map.
let cpuCount (dtb: uint64) (bound: uint64) : uint64 =
    if not (blobValid dtb bound) then 0UL
    else
        let limit = structEnd dtb
        let cpus = childNamed (rootNode dtb) limit 4UL 0x63707573UL // "cpus"
        let mutable node = 0UL
        if cpus <> 0UL then node <- firstChild cpus limit
        let mutable count = 0UL
        while node <> 0UL do
            if isDevice dtb node 3UL 0x637075UL then count <- count + 1UL // "cpu"
            node <- nextSibling node limit
        count

/// The enabled CPU at `index`, in the order cpuCount counts them.
let private cpuAt (dtb: uint64) (cpus: uint64) (index: uint64) : uint64 =
    let limit = structEnd dtb
    let mutable node = firstChild cpus limit
    let mutable left = index
    let mutable found = 0UL
    while found = 0UL && node <> 0UL do
        if isDevice dtb node 3UL 0x637075UL then // "cpu"
            if left = 0UL then found <- node else left <- left - 1UL
        node <- nextSibling node limit
    found

/// MPIDR affinity (Aff3 in bits 39:32, Aff2..Aff0 in 23:0) of the enabled CPU at
/// `index`. Zero is a valid affinity, so errors return 0xFFFFFFFFFFFFFFFFUL.
let cpuMpidr (dtb: uint64) (bound: uint64) (index: uint64) : uint64 =
    let mutable mpidr = 0xFFFFFFFFFFFFFFFFUL
    if blobValid dtb bound then
        let cpus = childNamed (rootNode dtb) (structEnd dtb) 4UL 0x63707573UL // "cpus"
        if cpus <> 0UL then
            // "#address" "-cells" and "#size-ce" "lls"
            let ac = cellCount (propNamed dtb cpus 14UL 0x2361646472657373UL 0x2D63656C6C73UL)
            let sizes = propNamed dtb cpus 11UL 0x2373697A652D6365UL 0x6C6C73UL
            if ac <> 0UL && sizes <> 0UL && propLen sizes = 4UL && be32 (propData sizes) = 0UL then
                let node = cpuAt dtb cpus index
                if node <> 0UL then
                    let reg = propNamed dtb node 3UL 0x726567UL 0UL // "reg"
                    if reg <> 0UL && propLen reg = (ac <<< 2) then
                        let id = readCells (propData reg) ac
                        // Only the bits of 0xFF00FFFFFF may be set.
                        if (id &&& 0xFFFFFF00FF000000UL) = 0UL then mpidr <- id
    mpidr

// ---- device helpers (validated blobs only) --------------------------------------

/// Property of `node` with a known name of 17 to 24 bytes, packed like textIs but
/// in three words.
let private propLong (dtb: uint64) (node: uint64) (len: uint64) (a: uint64) (b: uint64) (c: uint64) : uint64 =
    let limit = structEnd dtb
    let mutable prop = propFrom (tokenNext node limit) limit
    let mutable found = 0UL
    while found = 0UL && prop <> 0UL do
        let name = propName dtb prop
        if propNameLen dtb prop = len
           && textIs name 16UL 16UL a b
           && textIs (name + 16UL) (len - 16UL) (len - 16UL) c 0UL then found <- prop
        else prop <- propFrom (tokenNext prop limit) limit
    found

/// Value of a one-cell property; 0UL if it is missing or has another length.
let private cellOf (prop: uint64) : uint64 =
    if prop = 0UL || propLen prop <> 4UL then 0UL else be32 (propData prop)

/// The only enabled root child compatible with either of two names that differ
/// after their eighth byte; pass `rest` twice for a single name. No match and
/// several matches both return 0UL.
let private soleNode (dtb: uint64) (len: uint64) (first: uint64) (rest: uint64) (altRest: uint64) : uint64 =
    let limit = structEnd dtb
    let mutable node = firstChild (rootNode dtb) limit
    let mutable found = 0UL
    let mutable ok = true
    while ok && node <> 0UL do
        if (isCompatible dtb node len first rest
            || (altRest <> rest && isCompatible dtb node len first altRest))
           && enabled dtb node then
            if found = 0UL then found <- node else ok <- false
        node <- nextSibling node limit
    if ok then found else 0UL

/// A valid reg entry has a nonzero base clear of `mask` and at least `least` bytes.
let private windowOk (entry: uint64) (ac: uint64) (sc: uint64) (mask: uint64) (least: uint64) : bool =
    let start = readCells entry ac
    start <> 0UL && (start &&& mask) = 0UL && readCells (entry + (ac <<< 2)) sc >= least

// ---- PSCI -----------------------------------------------------------------------

/// PSCI 0.2+ conduit: 1UL for hvc, 2UL for smc. Only a root-level node is used.
let psciMethod (dtb: uint64) (bound: uint64) : uint64 =
    if not (blobValid dtb bound) then 0UL
    else
        // "arm,psci" "-1.0" or "-0.2"
        let node = soleNode dtb 12UL 0x61726D2C70736369UL 0x2D312E30UL 0x2D302E32UL
        if node = 0UL then 0UL
        else
            let conduit = propNamed dtb node 6UL 0x6D6574686F64UL 0UL // "method"
            if conduit = 0UL then 0UL
            elif valueIs conduit 3UL 0x687663UL then 1UL // "hvc"
            elif valueIs conduit 3UL 0x736D63UL then 2UL // "smc"
            else 0UL

// ---- GICv3 ----------------------------------------------------------------------

/// The phandle in the root's interrupt-parent; 0UL if missing or malformed.
let private rootParent (dtb: uint64) : uint64 =
    // "interrup" "t-parent"
    let handle = cellOf (propNamed dtb (rootNode dtb) 16UL 0x696E746572727570UL 0x742D706172656E74UL)
    if handle = 0xFFFFFFFFUL then 0UL else handle

/// How `node` claims the nonzero `handle`: 0UL if it does not, 1UL if that is its
/// only phandle property, 2UL if it has several, which is ambiguous.
let private phandleClaim (dtb: uint64) (node: uint64) (handle: uint64) : uint64 =
    let limit = structEnd dtb
    let mutable prop = propFrom (tokenNext node limit) limit
    let mutable count = 0UL
    let mutable matched = false
    while prop <> 0UL do
        if textIs (propName dtb prop) (propNameLen dtb prop) 7UL 0x7068616E646C65UL 0UL then // "phandle"
            count <- count + 1UL
            if cellOf prop = handle then matched <- true
        prop <- propFrom (tokenNext prop limit) limit
    if not matched then 0UL
    elif count = 1UL then 1UL
    else 2UL

/// The root child named by the root's interrupt-parent, if it is an enabled GICv3
/// interrupt controller with three-cell specifiers. A phandle claimed by several
/// root children is rejected whatever they are; other GICs are ignored.
let private gicNode (dtb: uint64) : uint64 =
    let handle = rootParent dtb
    let limit = structEnd dtb
    let mutable node = 0UL
    if handle <> 0UL then node <- firstChild (rootNode dtb) limit
    let mutable gic = 0UL
    let mutable ok = true
    while ok && node <> 0UL do
        let claim = phandleClaim dtb node handle
        if claim <> 0UL then
            if claim = 1UL && gic = 0UL then gic <- node else ok <- false
        node <- nextSibling node limit
    if not ok || gic = 0UL then 0UL
    elif not (enabled dtb gic && isCompatible dtb gic 10UL 0x61726D2C6769632DUL 0x7633UL) then 0UL // "arm,gic-" "v3"
    else
        // "interrup" "t-contro" "ller": a flag, so it must be empty
        let controller = propLong dtb gic 20UL 0x696E746572727570UL 0x742D636F6E74726FUL 0x6C6C6572UL
        if controller = 0UL || propLen controller <> 0UL then 0UL
        // "#interru" "pt-cells"
        elif cellOf (propNamed dtb gic 16UL 0x23696E7465727275UL 0x70742D63656C6C73UL) <> 3UL then 0UL
        else gic

/// The phandle of gicNode, or 0UL. Interrupt queries resolve it once and pass it to
/// specifierAt. It does not depend on the GIC's register windows.
let private gicHandle (dtb: uint64) : uint64 =
    if gicNode dtb = 0UL then 0UL else rootParent dtb

/// The distributor's reg entry; the redistributor region's entry follows it. Both
/// need 64 KiB alignment. They must hold the 64 KiB distributor frame and at least
/// one 128 KiB redistributor. Several redistributor regions are rejected, because
/// reporting only the first would hide CPUs.
let private gicEntry (dtb: uint64) (bound: uint64) : uint64 =
    if not (blobValid dtb bound) then 0UL
    else
        let node = gicNode dtb
        if node = 0UL then 0UL
        else
            let ac = addressCells dtb
            let sc = sizeCells dtb
            let step = (ac + sc) <<< 2
            let reg = validReg dtb node ac sc
            // "#redistr" "ibutor-r" "egions"
            let regions = propLong dtb node 22UL 0x2372656469737472UL 0x696275746F722D72UL 0x6567696F6E73UL
            if reg = 0UL || propLen reg < (step <<< 1) then 0UL
            elif regions <> 0UL && cellOf regions <> 1UL then 0UL
            // "redistri" "butor-st" "ride": any explicit stride, whatever its value.
            // The driver only walks contiguous frames sized by GICR_TYPER.VLPIS.
            elif propLong dtb node 20UL 0x7265646973747269UL 0x6275746F722D7374UL 0x72696465UL <> 0UL then 0UL
            else
                let dist = propData reg
                let redist = dist + step
                if not (windowOk dist ac sc 0xFFFFUL 0x10000UL) then 0UL
                elif not (windowOk redist ac sc 0xFFFFUL 0x20000UL) then 0UL
                elif disjoint (readCells dist ac) (readCells (dist + (ac <<< 2)) sc)
                              (readCells redist ac) (readCells (redist + (ac <<< 2)) sc) then dist
                else 0UL

let private gicRedistEntry (dtb: uint64) (bound: uint64) : uint64 =
    let dist = gicEntry dtb bound
    if dist = 0UL then 0UL else dist + ((addressCells dtb + sizeCells dtb) <<< 2)

/// Physical base of the GICv3 distributor.
let gicDistBase (dtb: uint64) (bound: uint64) : uint64 =
    entryBase dtb (gicEntry dtb bound)

let gicDistSize (dtb: uint64) (bound: uint64) : uint64 =
    entrySize dtb (gicEntry dtb bound)

/// Physical base of the GICv3 redistributor region.
let gicRedistBase (dtb: uint64) (bound: uint64) : uint64 =
    entryBase dtb (gicRedistEntry dtb bound)

/// Byte size of that region. It may not cover every CPU, so a walk over the
/// redistributors must stop at this size.
let gicRedistSize (dtb: uint64) (bound: uint64) : uint64 =
    entrySize dtb (gicRedistEntry dtb bound)

// ---- interrupts -----------------------------------------------------------------

/// Address of the three-cell GIC specifier at `index` for a direct child of the
/// root. interrupts-extended overrides interrupts, as the FDT spec requires. The
/// whole list must be well formed and routed to `phandle`, which is gicHandle's
/// result, and must hold exactly one entry if `single`.
let private specifierAt (dtb: uint64) (phandle: uint64) (node: uint64) (index: uint64) (single: bool) : uint64 =
    if phandle = 0UL then 0UL
    else
        let mutable ok = true
        // "interrup" "ts-exten" "ded"
        let mutable list = propLong dtb node 19UL 0x696E746572727570UL 0x74732D657874656EUL 0x646564UL
        let mutable lead = 4UL // each extended entry starts with its controller's phandle
        if list = 0UL then
            lead <- 0UL
            list <- propNamed dtb node 10UL 0x696E746572727570UL 0x7473UL // "interrup" "ts"
            // "interrup" "t-parent": if absent, the root's applies, which is `phandle`
            let parent = propNamed dtb node 16UL 0x696E746572727570UL 0x742D706172656E74UL
            if parent <> 0UL && cellOf parent <> phandle then ok <- false
        if not ok || list = 0UL then 0UL
        else
            let step = lead + 12UL
            let mutable p = propData list
            let mutable left = propLen list
            let mutable i = 0UL
            let mutable found = 0UL
            while ok && left <> 0UL do
                if left < step then ok <- false
                elif lead <> 0UL && be32 p <> phandle then ok <- false
                else
                    if i = index then found <- p + lead
                    i <- i + 1UL
                    p <- p + step
                    left <- left - step
            if single && i <> 1UL then ok <- false
            if ok then found else 0UL

/// INTID of a specifier of the given kind (0 SPI, 1 PPI) numbered below `count`.
/// The flags must be exactly 1 (rising edge) or 4 (level high).
let private intId (spec: uint64) (kind: uint64) (count: uint64) (first: uint64) : uint64 =
    if spec = 0UL || be32 spec <> kind then 0UL
    else
        let number = be32 (spec + 4UL)
        let flags = be32 (spec + 8UL)
        if number >= count || (flags <> 1UL && flags <> 4UL) then 0UL
        else first + number

// ---- timer ----------------------------------------------------------------------

/// INTID of the architected timer's PPI at `index`: 0 secure physical, 1 nonsecure
/// physical, 2 virtual. An interrupt-names list that does not start with "sec-phys"
/// describes another order and is rejected.
let private timerPpi (dtb: uint64) (bound: uint64) (index: uint64) : uint64 =
    if not (blobValid dtb bound) then 0UL
    else
        // "arm,armv" "8-timer"
        let node = soleNode dtb 15UL 0x61726D2C61726D76UL 0x382D74696D6572UL 0x382D74696D6572UL
        if node = 0UL then 0UL
        else
            let names = propNamed dtb node 15UL 0x696E746572727570UL 0x742D6E616D6573UL // "interrup" "t-names"
            let standard =
                names = 0UL
                || (propLen names >= 9UL
                    && textIs (propData names) 8UL 8UL 0x7365632D70687973UL 0UL // "sec-phys"
                    && readByte (propData names + 8UL) = 0UL)
            if standard then intId (specifierAt dtb (gicHandle dtb) node index false) 1UL 16UL 16UL
            else 0UL

/// Absolute INTID of the nonsecure EL1 physical timer.
let timerIrq (dtb: uint64) (bound: uint64) : uint64 = timerPpi dtb bound 1UL

/// Absolute INTID of the EL1 virtual timer.
let timerVirtIrq (dtb: uint64) (bound: uint64) : uint64 = timerPpi dtb bound 2UL

// ---- virtio-mmio ----------------------------------------------------------------

/// The node's reg is one window covering at least the virtio-mmio registers.
let private virtioRegOk (dtb: uint64) (node: uint64) (ac: uint64) (sc: uint64) : bool =
    let reg = validReg dtb node ac sc
    reg <> 0UL
    && propLen reg = ((ac + sc) <<< 2)
    && windowOk (propData reg) ac sc 3UL 0x100UL

/// Walk the enabled root-level virtio-mmio nodes. `want` selects the result: 0UL
/// their number, 1UL the node at `index`, 2UL that node's INTID. Each must have a
/// valid reg and exactly one valid SPI routed to the GIC. A defect in any of them
/// fails every query, so indices never shift and no transport lacks an interrupt.
let private virtioScan (dtb: uint64) (bound: uint64) (index: uint64) (want: uint64) : uint64 =
    if not (blobValid dtb bound) then 0UL
    else
        let phandle = gicHandle dtb
        let limit = structEnd dtb
        let ac = addressCells dtb
        let sc = sizeCells dtb
        let mutable node = firstChild (rootNode dtb) limit
        let mutable count = 0UL
        let mutable found = 0UL
        let mutable ok = true
        while ok && node <> 0UL do
            // "virtio,m" "mio"
            if isCompatible dtb node 11UL 0x76697274696F2C6DUL 0x6D696FUL && enabled dtb node then
                let irq = intId (specifierAt dtb phandle node 0UL true) 0UL 988UL 32UL
                if irq = 0UL || not (virtioRegOk dtb node ac sc) then ok <- false
                elif count = index then
                    if want = 2UL then found <- irq else found <- node
                count <- count + 1UL
            node <- nextSibling node limit
        if not ok then 0UL
        elif want = 0UL then count
        else found

let private virtioEntry (dtb: uint64) (bound: uint64) (index: uint64) : uint64 =
    let node = virtioScan dtb bound index 1UL
    if node = 0UL then 0UL else propData (propNamed dtb node 3UL 0x726567UL 0UL) // "reg"

/// Number of virtio-mmio transports. A transport may have no device behind it.
let virtioCount (dtb: uint64) (bound: uint64) : uint64 =
    virtioScan dtb bound 0UL 0UL

/// Physical base of the transport at `index`, in tree order.
let virtioBase (dtb: uint64) (bound: uint64) (index: uint64) : uint64 =
    entryBase dtb (virtioEntry dtb bound index)

let virtioSize (dtb: uint64) (bound: uint64) (index: uint64) : uint64 =
    entrySize dtb (virtioEntry dtb bound index)

/// Absolute INTID of that transport's SPI (32 to 1019).
let virtioIrq (dtb: uint64) (bound: uint64) (index: uint64) : uint64 =
    virtioScan dtb bound index 2UL
