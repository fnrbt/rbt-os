/// Parameterized ARM64 Stage-1 MMU granule geometry, TCR_EL1 encoding, >40-bit PA (IPS 32..48),
/// TTBR1_EL1 / TTBR0_EL1 split helpers, ASID/TLBI ASIDE1IS encodings, and generic 3-/4-level
/// page-table mapper & walker supporting both 4 KiB (QEMU virt / Snapdragon) and 16 KiB (Apple Silicon).
///
/// All `uint64`-parameterized functions follow the freestanding no-alloc kernel subset (scalars,
/// loops, direct calls, no heap). The idiomatic `PageGranule` DU wrappers delegate to them.
module ArmMmuGranule

// ---- Granule Representation ----------------------------------------------------

/// Translation granule selection.
type PageGranule =
    | Granule4K
    | Granule16K

[<Literal>]
let Granule4KId = 0UL
[<Literal>]
let Granule16KId = 1UL

/// Descriptor types.
[<Literal>]
let DescInvalid = 0UL
[<Literal>]
let DescBlock = 1UL
[<Literal>]
let DescTable = 3UL
[<Literal>]
let DescPage = 3UL

/// TCR_EL1.TG0 encodings (bits [15:14]).
[<Literal>]
let TcrTg0_4K = 0UL   // 0b00
[<Literal>]
let TcrTg0_16K = 2UL  // 0b10

/// TCR_EL1.TG1 encodings (bits [31:30]).
[<Literal>]
let TcrTg1_4K = 2UL   // 0b10
[<Literal>]
let TcrTg1_16K = 1UL  // 0b01

/// TCR_EL1.IPS encodings (bits [34:32]).
[<Literal>]
let Ips32Bit = 0UL    // 4 GiB
[<Literal>]
let Ips36Bit = 1UL    // 64 GiB
[<Literal>]
let Ips40Bit = 2UL    // 1 TiB
[<Literal>]
let Ips42Bit = 3UL    // 4 TiB (Apple M1)
[<Literal>]
let Ips44Bit = 4UL    // 16 TiB
[<Literal>]
let Ips48Bit = 5UL    // 256 TiB

let private read64 (pa: uint64) : uint64 =
    uint64 (Addr.kRd64 (Addr.kvaOfPaddr (Addr.paddrOf (int64 pa))) 0<bytes>)

let private write64 (pa: uint64) (value: uint64) : unit =
    Addr.kWr64 (Addr.kvaOfPaddr (Addr.paddrOf (int64 pa))) 0<bytes> (int64 value)

// ---- Freestanding Granule Geometry (uint64 granuleId) --------------------------

let pageShiftId (granuleId: uint64) : uint64 =
    if granuleId = Granule16KId then 14UL else 12UL

let pageSizeId (granuleId: uint64) : uint64 =
    if granuleId = Granule16KId then 16384UL else 4096UL

let pageMaskId (granuleId: uint64) : uint64 =
    pageSizeId granuleId - 1UL

let levelBitsId (granuleId: uint64) : uint64 =
    if granuleId = Granule16KId then 11UL else 9UL

let entriesPerTableId (granuleId: uint64) : uint64 =
    if granuleId = Granule16KId then 2048UL else 512UL

let blockSizeL2Id (granuleId: uint64) : uint64 =
    if granuleId = Granule16KId then 0x2000000UL else 0x200000UL

let tcrTg0Id (granuleId: uint64) : uint64 =
    if granuleId = Granule16KId then TcrTg0_16K else TcrTg0_4K

let tcrTg1Id (granuleId: uint64) : uint64 =
    if granuleId = Granule16KId then TcrTg1_16K else TcrTg1_4K

/// Bit shift of the table index at `level` (0..3).
/// 4 KiB:  L0=39, L1=30, L2=21, L3=12.
/// 16 KiB: L0=47, L1=36, L2=25, L3=14.
let levelShiftId (granuleId: uint64) (level: uint64) : uint64 =
    if granuleId = Granule16KId then
        if level = 0UL then 47UL
        elif level = 1UL then 36UL
        elif level = 2UL then 25UL
        else 14UL
    else
        if level = 0UL then 39UL
        elif level = 1UL then 30UL
        elif level = 2UL then 21UL
        else 12UL

/// Maximum number of entries at `level` (note: 16 KiB L0 has only 2 entries for bit [47]).
let levelEntriesId (granuleId: uint64) (level: uint64) : uint64 =
    if granuleId = Granule16KId && level = 0UL then 2UL
    else entriesPerTableId granuleId

/// Table index of `va` at `level` (0..3).
let levelIndexId (granuleId: uint64) (level: uint64) (va: uint64) : uint64 =
    let shift = int (levelShiftId granuleId level)
    let mask = levelEntriesId granuleId level - 1UL
    (va >>> shift) &&& mask

/// First translation level for `vaBits` (16..48) under the given granule.
/// Returns 0, 1, or 2; returns 0xFFFFFFFFFFFFFFFFUL if `vaBits` is out of range.
let startLevelId (granuleId: uint64) (vaBits: uint64) : uint64 =
    if vaBits < 16UL || vaBits > 48UL then 0xFFFFFFFFFFFFFFFFUL
    elif granuleId = Granule16KId then
        if vaBits <= 25UL then 2UL
        elif vaBits <= 36UL then 1UL
        else 0UL
    else
        if vaBits <= 30UL then 2UL
        elif vaBits <= 39UL then 1UL
        else 0UL

/// Output address mask in a table or page descriptor (up to 48-bit PA).
let oaMaskId (granuleId: uint64) : uint64 =
    if granuleId = Granule16KId then 0x0000FFFFFFFFC000UL
    else 0x0000FFFFFFFFF000UL

/// Physical address width in bits for TCR_EL1.IPS (0..5); 0UL if invalid.
let paBitsForIps (ips: uint64) : uint64 =
    if ips = Ips32Bit then 32UL
    elif ips = Ips36Bit then 36UL
    elif ips = Ips40Bit then 40UL
    elif ips = Ips42Bit then 42UL
    elif ips = Ips44Bit then 44UL
    elif ips = Ips48Bit then 48UL
    else 0UL

/// Maximum physical address ceiling (exclusive) for TCR_EL1.IPS (0..5); 0UL if invalid.
let paLimitForIps (ips: uint64) : uint64 =
    let bits = paBitsForIps ips
    if bits = 0UL then 0UL else 1UL <<< int bits

/// Encode PA bit width (32, 36, 40, 42, 44, 48) into TCR_EL1.IPS; 0xFFFFFFFFFFFFFFFFUL if unsupported.
let encodeIps (paBits: uint64) : uint64 =
    if paBits = 32UL then Ips32Bit
    elif paBits = 36UL then Ips36Bit
    elif paBits = 40UL then Ips40Bit
    elif paBits = 42UL then Ips42Bit
    elif paBits = 44UL then Ips44Bit
    elif paBits = 48UL then Ips48Bit
    else 0xFFFFFFFFFFFFFFFFUL

/// Encode a full 64-bit TCR_EL1 value for Inner Shareable WBWA walks on both TTBR0 and TTBR1.
/// `vaBits0` / `vaBits1`: VA widths in bits (16..48), so T0SZ = 64 - vaBits0, T1SZ = 64 - vaBits1.
/// `ips`: 0..5 (32..48-bit PA). `epd0`/`epd1`: disable walk flags. `asid16`: true for 16-bit ASID.
let encodeTcrId
    (granuleId: uint64) (vaBits0: uint64) (vaBits1: uint64)
    (ips: uint64) (epd0: bool) (epd1: bool) (asid16: bool) : uint64 =
    if vaBits0 < 16UL || vaBits0 > 48UL || vaBits1 < 16UL || vaBits1 > 48UL || paBitsForIps ips = 0UL then 0UL
    else
        let t0sz = (64UL - vaBits0) &&& 0x3FUL
        let t1sz = (64UL - vaBits1) &&& 0x3FUL
        let tg0 = tcrTg0Id granuleId
        let tg1 = tcrTg1Id granuleId
        // IRGN=01 (WBWA), ORGN=01 (WBWA), SH=11 (Inner Shareable)
        let walkAttrs0 = (1UL <<< 8) ||| (1UL <<< 10) ||| (3UL <<< 12)
        let walkAttrs1 = if epd1 then 0UL else (1UL <<< 24) ||| (1UL <<< 26) ||| (3UL <<< 28)
        let epd0Bit = if epd0 then 1UL <<< 7 else 0UL
        let epd1Bit = if epd1 then 1UL <<< 23 else 0UL
        let asBit = if asid16 then 1UL <<< 36 else 0UL
        t0sz
        ||| epd0Bit
        ||| (if epd0 then 0UL else walkAttrs0)
        ||| (tg0 <<< 14)
        ||| (t1sz <<< 16)
        ||| epd1Bit
        ||| walkAttrs1
        ||| (tg1 <<< 30)
        ||| ((ips &&& 7UL) <<< 32)
        ||| asBit

// ---- TTBR1 / TTBR0 Split, ASID & TLBI ASIDE1IS ---------------------------------

/// Lowest canonical upper-half kernel VA for a `vaBits`-wide TTBR1 region.
/// 39-bit: 0xFFFFFF8000000000UL, 47-bit: 0xFFFF800000000000UL, 48-bit: 0xFFFF000000000000UL.
let kernelVaBase (vaBits: uint64) : uint64 =
    if vaBits < 16UL || vaBits > 48UL then 0UL
    else ~~~((1UL <<< int vaBits) - 1UL)

/// True if `va` lies in the upper-half TTBR1 address space for `vaBits`.
let isKernelVa (vaBits: uint64) (va: uint64) : bool =
    let baseVa = kernelVaBase vaBits
    baseVa <> 0UL && (va &&& baseVa) = baseVa

/// True if `va` lies in the lower-half TTBR0 address space for `vaBits`.
let isUserVa (vaBits: uint64) (va: uint64) : bool =
    let baseVa = kernelVaBase vaBits
    baseVa <> 0UL && (va &&& baseVa) = 0UL

/// Map physical address `pa` into the upper-half kernel linear window.
let paToKernelVa (vaBits: uint64) (pa: uint64) : uint64 =
    kernelVaBase vaBits ||| (pa &&& ((1UL <<< int vaBits) - 1UL))

/// Pack a physical table root (bits [47:0]) with an ASID masked to active width
/// (`asidBits16 = true` -> 16-bit ASID when TCR_EL1.AS=1; `false` -> 8-bit ASID).
let ttbrWithAsidWidth (rootPa: uint64) (asid: uint64) (asidBits16: bool) : uint64 =
    let mask = if asidBits16 then 0xFFFFUL else 0xFFUL
    ((asid &&& mask) <<< 48) ||| (rootPa &&& 0x0000FFFFFFFFFFFFUL)

/// Pack a physical table root (bits [47:0]) with a 16-bit ASID (bits [63:48]).
let ttbrWithAsid (rootPa: uint64) (asid: uint64) : uint64 =
    ttbrWithAsidWidth rootPa asid true

let asidOfTtbr (ttbr: uint64) : uint64 = (ttbr >>> 48) &&& 0xFFFFUL

let rootOfTtbr (ttbr: uint64) : uint64 = ttbr &&& 0x0000FFFFFFFFFFFFUL

/// Encode operand for `TLBI ASIDE1IS, Xt` masked to active ASID width (8-bit or 16-bit).
let tlbiAside1isOperandWidth (asid: uint64) (asidBits16: bool) : uint64 =
    let mask = if asidBits16 then 0xFFFFUL else 0xFFUL
    (asid &&& mask) <<< 48

/// Encode operand for `TLBI ASIDE1IS, Xt` (ASID in bits [63:48], RES0 in [47:0]).
let tlbiAside1isOperand (asid: uint64) : uint64 = tlbiAside1isOperandWidth asid true

/// Encode operand for `TLBI VAE1IS, Xt` (ASID in bits [63:48], VA[55:12] in [43:0]).
let tlbiVae1isOperand (asid: uint64) (va: uint64) : uint64 =
    ((asid &&& 0xFFFFUL) <<< 48) ||| ((va >>> 12) &&& 0x00000FFFFFFFFFFFUL)

// ---- Parameterized 3-/4-Level Page-Table Map & Walk ----------------------------

let private zeroTable (pa: uint64) (size: uint64) : unit =
    let mutable off = 0UL
    while off < size do
        write64 (pa + off) 0UL
        off <- off + 8UL

/// Map one page (`va` -> `pa`) with `attrs` in a 3- or 4-level translation table of `granuleId`.
/// Guards `poolLimit < pSize` underflow, emits DSB/DMB store barrier (`Mem.kFlushFence`) after
/// zeroing each newly allocated table BEFORE publishing `DescTable`, and enforces break-before-make
/// (clear -> barrier -> optional TLBI -> barrier -> write -> barrier) on live leaf replacement.
let mapPageWithPoolBbm
    (granuleId: uint64) (vaBits: uint64) (paBits: uint64)
    (root: uint64) (va: uint64) (pa: uint64) (attrs: uint64)
    (poolNextPtr: uint64) (poolLimit: uint64) (tlbiVa: uint64 -> unit) : bool =
    let pSize = pageSizeId granuleId
    let pMask = pageMaskId granuleId
    let startLvl = startLevelId granuleId vaBits
    let paLimit = if paBits >= 32UL && paBits <= 48UL then 1UL <<< int paBits else 0UL
    if startLvl > 2UL || paLimit = 0UL || root = 0UL || (root &&& pMask) <> 0UL then false
    elif (va &&& pMask) <> 0UL || (pa &&& pMask) <> 0UL || pa >= paLimit then false
    else
        let oaMask = oaMaskId granuleId
        let mutable table = root
        let mutable lvl = startLvl
        let mutable ok = true
        while ok && lvl < 3UL do
            let idx = levelIndexId granuleId lvl va
            let slot = table + (idx <<< 3)
            let entry = read64 slot
            if entry = 0UL then
                let nextPa = read64 poolNextPtr
                if nextPa = 0UL || (nextPa &&& pMask) <> 0UL || poolLimit < pSize || nextPa > poolLimit - pSize then
                    ok <- false
                else
                    write64 poolNextPtr (nextPa + pSize)
                    zeroTable nextPa pSize
                    // Ensure zeroed child table is visible to page-table walkers before publishing DescTable (DSB ISHST).
                    Mem.kFlushFence ()
                    write64 slot ((nextPa &&& oaMask) ||| DescTable)
                    Mem.kFlushFence ()
                    table <- nextPa
            elif (entry &&& 3UL) = DescTable then
                table <- entry &&& oaMask
            else
                ok <- false // block collision
            lvl <- lvl + 1UL
        if not ok then false
        else
            let leafSlot = table + (levelIndexId granuleId 3UL va <<< 3)
            let existing = read64 leafSlot
            let desc = (pa &&& oaMask) ||| (attrs &&& ~~~oaMask &&& ~~~3UL) ||| DescPage
            if (existing &&& 1UL) <> 0UL then
                // Break-before-make (ARMv8 D5.10.1): invalidate old entry, fence, TLBI, fence, then install new entry.
                write64 leafSlot DescInvalid
                Mem.kFlushFence ()
                tlbiVa va
                Mem.kFlushFence ()
            write64 leafSlot desc
            Mem.kFlushFence ()
            true

let mapPageWithPool
    (granuleId: uint64) (vaBits: uint64) (paBits: uint64)
    (root: uint64) (va: uint64) (pa: uint64) (attrs: uint64)
    (poolNextPtr: uint64) (poolLimit: uint64) : bool =
    mapPageWithPoolBbm granuleId vaBits paBits root va pa attrs poolNextPtr poolLimit (fun _ -> ())

/// Map one L2 block (`2 MiB` for 4K, `32 MiB` for 16K) at `va` -> `pa`.
/// Refuses to overwrite a live L2 `DescTable` descriptor, guards `poolLimit < pSize` underflow,
/// and enforces DSB/DMB store barrier + break-before-make on live block updates.
let mapBlockL2WithPoolBbm
    (granuleId: uint64) (vaBits: uint64) (paBits: uint64)
    (root: uint64) (va: uint64) (pa: uint64) (attrs: uint64)
    (poolNextPtr: uint64) (poolLimit: uint64) (tlbiVa: uint64 -> unit) : bool =
    let pSize = pageSizeId granuleId
    let pMask = pageMaskId granuleId
    let bSize = blockSizeL2Id granuleId
    let bMask = bSize - 1UL
    let startLvl = startLevelId granuleId vaBits
    let paLimit = if paBits >= 32UL && paBits <= 48UL then 1UL <<< int paBits else 0UL
    if startLvl > 2UL || paLimit = 0UL || root = 0UL || (root &&& pMask) <> 0UL then false
    elif (va &&& bMask) <> 0UL || (pa &&& bMask) <> 0UL || pa >= paLimit then false
    else
        let oaMask = oaMaskId granuleId
        let mutable table = root
        let mutable lvl = startLvl
        let mutable ok = true
        while ok && lvl < 2UL do
            let idx = levelIndexId granuleId lvl va
            let slot = table + (idx <<< 3)
            let entry = read64 slot
            if entry = 0UL then
                let nextPa = read64 poolNextPtr
                if nextPa = 0UL || (nextPa &&& pMask) <> 0UL || poolLimit < pSize || nextPa > poolLimit - pSize then
                    ok <- false
                else
                    write64 poolNextPtr (nextPa + pSize)
                    zeroTable nextPa pSize
                    Mem.kFlushFence ()
                    write64 slot ((nextPa &&& oaMask) ||| DescTable)
                    Mem.kFlushFence ()
                    table <- nextPa
            elif (entry &&& 3UL) = DescTable then
                table <- entry &&& oaMask
            else
                ok <- false
            lvl <- lvl + 1UL
        if not ok then false
        else
            let blockSlot = table + (levelIndexId granuleId 2UL va <<< 3)
            let existing = read64 blockSlot
            // Never overwrite a live L2 page-table descriptor with a block.
            if (existing &&& 3UL) = DescTable then false
            else
                let blockOaMask = oaMask &&& ~~~bMask
                let desc = (pa &&& blockOaMask) ||| (attrs &&& ~~~oaMask &&& ~~~3UL) ||| DescBlock
                if (existing &&& 1UL) <> 0UL then
                    write64 blockSlot DescInvalid
                    Mem.kFlushFence ()
                    tlbiVa va
                    Mem.kFlushFence ()
                write64 blockSlot desc
                Mem.kFlushFence ()
                true

let mapBlockL2WithPool
    (granuleId: uint64) (vaBits: uint64) (paBits: uint64)
    (root: uint64) (va: uint64) (pa: uint64) (attrs: uint64)
    (poolNextPtr: uint64) (poolLimit: uint64) : bool =
    mapBlockL2WithPoolBbm granuleId vaBits paBits root va pa attrs poolNextPtr poolLimit (fun _ -> ())

/// Walk a translation table for `va` under `(granuleId, vaBits)`.
/// Returns the translated physical address (including page/block offset), or `0xFFFFFFFFFFFFFFFFUL`
/// if unmapped/faulting. Works for both lower-half (`TTBR0`) and upper-half (`TTBR1`) VAs.
let walkId (granuleId: uint64) (vaBits: uint64) (root: uint64) (va: uint64) : uint64 =
    let pMask = pageMaskId granuleId
    let startLvl = startLevelId granuleId vaBits
    if startLvl > 2UL || root = 0UL || (root &&& pMask) <> 0UL then 0xFFFFFFFFFFFFFFFFUL
    else
        let oaMask = oaMaskId granuleId
        let mutable table = root
        let mutable lvl = startLvl
        let mutable result = 0xFFFFFFFFFFFFFFFFUL
        let mutable walking = true
        while walking do
            let slot = table + (levelIndexId granuleId lvl va <<< 3)
            let entry = read64 slot
            let kind = entry &&& 3UL
            if lvl < 3UL then
                if kind = DescTable then
                    table <- entry &&& oaMask
                    lvl <- lvl + 1UL
                elif kind = DescBlock && (lvl = 2UL || (lvl = 1UL && granuleId = Granule4KId)) then
                    let shift = int (levelShiftId granuleId lvl)
                    let blockMask = (1UL <<< shift) - 1UL
                    let basePa = entry &&& oaMask &&& ~~~blockMask
                    result <- basePa ||| (va &&& blockMask)
                    walking <- false
                else
                    walking <- false
            else
                if kind = DescPage then
                    result <- (entry &&& oaMask) ||| (va &&& pMask)
                walking <- false
        result

// ---- Idiomatic PageGranule DU API (host & high-level HAL callers) --------------

let granuleToId (g: PageGranule) : uint64 =
    match g with
    | Granule4K -> Granule4KId
    | Granule16K -> Granule16KId

let granuleOfId (id: uint64) : PageGranule =
    if id = Granule16KId then Granule16K else Granule4K

let pageShift (g: PageGranule) : uint64 = pageShiftId (granuleToId g)
let pageSize (g: PageGranule) : uint64 = pageSizeId (granuleToId g)
let levelBits (g: PageGranule) : uint64 = levelBitsId (granuleToId g)
let entriesPerTable (g: PageGranule) : uint64 = entriesPerTableId (granuleToId g)
let blockSizeL2 (g: PageGranule) : uint64 = blockSizeL2Id (granuleToId g)
let tcrTg0 (g: PageGranule) : uint64 = tcrTg0Id (granuleToId g)
let tcrTg1 (g: PageGranule) : uint64 = tcrTg1Id (granuleToId g)
let levelShift (g: PageGranule) (level: uint64) : uint64 = levelShiftId (granuleToId g) level
let levelIndex (g: PageGranule) (level: uint64) (va: uint64) : uint64 = levelIndexId (granuleToId g) level va
let startLevel (g: PageGranule) (vaBits: uint64) : uint64 = startLevelId (granuleToId g) vaBits

let encodeTcr
    (g: PageGranule) (vaBits0: uint64) (vaBits1: uint64)
    (ips: uint64) (epd0: bool) (epd1: bool) (asid16: bool) : uint64 =
    encodeTcrId (granuleToId g) vaBits0 vaBits1 ips epd0 epd1 asid16

let walk (g: PageGranule) (vaBits: uint64) (root: uint64) (va: uint64) : uint64 =
    walkId (granuleToId g) vaBits root va

let mapPage
    (g: PageGranule) (vaBits: uint64) (paBits: uint64)
    (root: uint64) (va: uint64) (pa: uint64) (attrs: uint64)
    (poolNextPtr: uint64) (poolLimit: uint64) : bool =
    mapPageWithPool (granuleToId g) vaBits paBits root va pa attrs poolNextPtr poolLimit

let mapBlockL2
    (g: PageGranule) (vaBits: uint64) (paBits: uint64)
    (root: uint64) (va: uint64) (pa: uint64) (attrs: uint64)
    (poolNextPtr: uint64) (poolLimit: uint64) : bool =
    mapBlockL2WithPool (granuleToId g) vaBits paBits root va pa attrs poolNextPtr poolLimit
