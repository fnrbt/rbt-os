module ArchMmu

// ============================================================================
// ARM64 MMU HAL: TTBR0_EL1 / ASID address spaces, 4 KiB / 16 KiB granule
// support (ArmMmuGranule), TLBI invalidation, and strict EL0 Read-Only UXN+PXN
// leaf descriptor encoding for the shared ClockPage (RBTCLK01).
// ============================================================================

open Raw

// ARM64 granule geometry (4 KiB default; 16 KiB Apple Silicon supported via ArmMmuGranule).
[<Literal>]
let pageSizeBytes = 4096
[<Literal>]
let pageShift = 12

// ARMv8-A Stage-1 4 KiB L3 descriptor bits:
//   bits [1:0]  = 11 (Valid + Page)
//   bits [4:2]  = 000 (MAIR AttrIndx 0 = Normal WBWA)
//   bits [7:6]  = 11 (AP[2:1]: EL1/EL0 Read-Only!)
//   bits [9:8]  = 11 (SH: Inner Shareable)
//   bit  10     = 1  (AF: Access Flag)
//   bit  11     = 1  (nG: Non-Global / ASID-tagged)
//   bit  53     = 1  (PXN: Privileged Execute-Never)
//   bit  54     = 1  (UXN: Unprivileged Execute-Never)
//   bit  55     = 1  (SW Loan bit)
[<Literal>]
let private DescAddrMask = 0x0000FFFFFFFFF000L
[<Literal>]
let private DescValidPage = 3L
[<Literal>]
let private DescTable = 3L
[<Literal>]
let private DescApRoUser = 0xC0L       // AP[2:1] = 11 (EL1/EL0 RO)
[<Literal>]
let private DescApMask = 0xC0L
[<Literal>]
let private DescShIs = 0x300L
[<Literal>]
let private DescAf = 0x400L
[<Literal>]
let private DescNg = 0x800L
let private descPxn : int64 = 1L <<< 53
let private descUxn : int64 = 1L <<< 54
let private descLoan : int64 = 1L <<< 55

/// Physical 4 KiB page allocator backed by the boot ArmPages bitmap allocator.
let pageAllocK () : KPtr =
    let pa = archHalCall1 24 1L
    if pa = 0L then kptrNull else kptrOf pa

let pageFreeK (k: KPtr) : unit =
    if k <> kptrNull then
        archHalCall2 25 (int64 k) 1L |> ignore

let currentSpace () : PAddr =
    paddrOf (archHalCall0 16 &&& DescAddrMask)

let switchSpace (rootPhys: PAddr) (asid: int) : unit =
    let ttbr0 = (int64 rootPhys &&& DescAddrMask) ||| ((int64 (asid &&& 0xFF)) <<< 48)
    archHalCall1 17 ttbr0 |> ignore

let tlbFlushPage (va: int64) (asid: int) : unit =
    archHalCall2 18 va (int64 (asid &&& 0xFF)) |> ignore

let tlbFlushAll () : unit =
    archHalCall0 19 |> ignore

/// Encode a strict ARMv8 Read-Only + EL0-accessible + UXN + PXN leaf PTE.
let roUserNxPte (pa: PAddr) (loan: bool) : int64 =
    let loanBit = if loan then descLoan else 0L
    (int64 pa &&& DescAddrMask) ||| descUxn ||| descPxn ||| loanBit ||| DescNg ||| DescAf ||| DescShIs ||| DescApRoUser ||| DescValidPage

/// Verify that an ARMv8 leaf PTE enforces Valid+Page, AP=11 (EL0 RO), UXN=1, PXN=1.
let isStrictRoUserNxPte (pte: int64) : bool =
    (pte &&& 3L = 3L) &&
    (pte &&& DescApMask = DescApRoUser) &&
    (pte &&& descUxn <> 0L) &&
    (pte &&& descPxn <> 0L)

/// Table descriptor pointing to a shared RO L3 page table.
let sharedRoPde (ptPhys: PAddr) : int64 =
    (int64 ptPhys &&& DescAddrMask) ||| descLoan ||| DescTable

let private ensureTable (entryAddr: int64) : int64 =
    let cur = rd64 entryAddr
    if cur &&& 3L = 3L then cur &&& DescAddrMask
    else
        let p = pageAllocK ()
        if p = kptrNull then 0L
        else
            kZero p pageBytes
            let pa = int64 p &&& DescAddrMask
            wr64 entryAddr (pa ||| DescTable)
            pa

/// Map a single 4 KiB page inside a 3-level (39-bit VA) ARMv8 TTBR0 space rooted at `rootPhys`.
let mapPage (rootPhys: PAddr) (va: int64) (pa: PAddr) (flags: int64) : bool =
    if rootPhys = paddrOf 0L then false
    else
        let l1 = int64 rootPhys &&& DescAddrMask
        let i1 = int ((va >>> 30) &&& 0x1FFL)
        let i2 = int ((va >>> 21) &&& 0x1FFL)
        let i3 = int ((va >>> 12) &&& 0x1FFL)
        let l2 = ensureTable (l1 + int64 (i1 * 8))
        if l2 = 0L then false
        else
            let l3 = ensureTable (l2 + int64 (i2 * 8))
            if l3 = 0L then false
            else
                wr64 (l3 + int64 (i3 * 8)) ((int64 pa &&& DescAddrMask) ||| flags)
                ArchHw.dsb ()
                true

/// Unmap a single 4 KiB page and return its previous physical address (or 0).
let unmapPage (rootPhys: PAddr) (va: int64) : PAddr =
    if rootPhys = paddrOf 0L then paddrOf 0L
    else
        let l1 = int64 rootPhys &&& DescAddrMask
        let e1 = rd64 (l1 + int64 (int ((va >>> 30) &&& 0x1FFL) * 8))
        if e1 &&& 3L <> 3L then paddrOf 0L
        else
            let l2 = e1 &&& DescAddrMask
            let e2 = rd64 (l2 + int64 (int ((va >>> 21) &&& 0x1FFL) * 8))
            if e2 &&& 3L <> 3L then paddrOf 0L
            else
                let l3 = e2 &&& DescAddrMask
                let off = int64 (int ((va >>> 12) &&& 0x1FFL) * 8)
                let e3 = rd64 (l3 + off)
                if e3 &&& 3L <> 3L then paddrOf 0L
                else
                    wr64 (l3 + off) 0L
                    ArchHw.dsb ()
                    paddrOf (e3 &&& DescAddrMask)
