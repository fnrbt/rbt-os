module ArchMmu

// ============================================================================
// x86_64 MMU HAL: CR3/PCID 4-level PML4 address spaces, INVPCID/CR4.PGE TLB
// invalidation, and strict Read-Only User NX leaf PTE encoding for ClockPage.
// ============================================================================

open Raw

[<Literal>]
let pageSizeBytes = 4096
[<Literal>]
let pageShift = 12

[<Literal>]
let private PteAddrMask = 0x000FFFFFFFFFF000L
[<Literal>]
let private PteLoanBit = 0x200L
let private pteNxBit : int64 = 1L <<< 63

let currentSpace () : PAddr = paddrOf (readCr3 () &&& PteAddrMask)

let switchSpace (rootPhys: PAddr) (pcid: int) : unit =
    let raw = (int64 rootPhys &&& PteAddrMask) ||| (if pcidEnabled () then int64 (pcid &&& 0xFFF) else 0L)
    writeCr3 raw

let tlbFlushPage (va: int64) (pcid: int) : unit =
    if pcidEnabled () then
        cpuInvpcid 0 (pcid &&& 0xFFF) va
    else
        pageTlbFlushAll ()

let tlbFlushAll () : unit = pageTlbFlushAll ()

/// Encode a strict Read-Only + User + Present + NX leaf PTE (WRITE=0).
let roUserNxPte (pa: PAddr) (loan: bool) : int64 =
    let loanFlag = if loan then PteLoanBit else 0L
    (int64 pa &&& PteAddrMask) ||| pteNxBit ||| loanFlag ||| 5L

/// Verify that a leaf PTE enforces strict Present=1, Write=0, User=1, NX=1.
let isStrictRoUserNxPte (pte: int64) : bool =
    (pte &&& 1L <> 0L) &&
    (pte &&& 2L = 0L) &&
    (pte &&& 4L <> 0L) &&
    (pte &&& pteNxBit <> 0L)

/// Borrowed PDE pointing to a shared RO page table (Present=1, Write=0, User=1, Loan=1).
let sharedRoPde (ptPhys: PAddr) : int64 =
    (int64 ptPhys &&& PteAddrMask) ||| PteLoanBit ||| 5L

/// Map a single 4 KiB page inside a 4-level PML4 address space rooted at `rootPhys`.
let mapPage (rootPhys: PAddr) (va: int64) (pa: PAddr) (flags: int64) : bool =
    if rootPhys = paddrOf 0L then false
    else
        let pml4 = kvaOfPaddr rootPhys
        let i4 = int ((va >>> 39) &&& 0x1FFL)
        let i3 = int ((va >>> 30) &&& 0x1FFL)
        let i2 = int ((va >>> 21) &&& 0x1FFL)
        let i1 = int ((va >>> 12) &&& 0x1FFL)
        let pdpt = pageTableEnsureK (kAdd pml4 ((i4 * 8) * 1<bytes>))
        if pdpt = kptrNull then false
        else
            let pd = pageTableEnsureK (kAdd pdpt ((i3 * 8) * 1<bytes>))
            if pd = kptrNull then false
            else
                let pt = pageTableEnsureK (kAdd pd ((i2 * 8) * 1<bytes>))
                if pt = kptrNull then false
                else
                    kWr64 pt ((i1 * 8) * 1<bytes>) ((int64 pa &&& PteAddrMask) ||| flags)
                    true

/// Unmap a single 4 KiB page and return its previous physical address (or 0).
let unmapPage (rootPhys: PAddr) (va: int64) : PAddr =
    if rootPhys = paddrOf 0L then paddrOf 0L
    else
        let pml4 = kvaOfPaddr rootPhys
        let e4 = kRd64 pml4 ((int ((va >>> 39) &&& 0x1FFL) * 8) * 1<bytes>)
        if e4 &&& 1L = 0L then paddrOf 0L
        else
            let pdpt = kvaOfPaddr (paddrOf (e4 &&& PteAddrMask))
            let e3 = kRd64 pdpt ((int ((va >>> 30) &&& 0x1FFL) * 8) * 1<bytes>)
            if e3 &&& 1L = 0L || e3 &&& 0x80L <> 0L then paddrOf 0L
            else
                let pd = kvaOfPaddr (paddrOf (e3 &&& PteAddrMask))
                let e2 = kRd64 pd ((int ((va >>> 21) &&& 0x1FFL) * 8) * 1<bytes>)
                if e2 &&& 1L = 0L || e2 &&& 0x80L <> 0L then paddrOf 0L
                else
                    let pt = kvaOfPaddr (paddrOf (e2 &&& PteAddrMask))
                    let off = (int ((va >>> 12) &&& 0x1FFL) * 8) * 1<bytes>
                    let e1 = kRd64 pt off
                    if e1 &&& 1L = 0L then paddrOf 0L
                    else
                        kWr64 pt off 0L
                        paddrOf (e1 &&& PteAddrMask)
