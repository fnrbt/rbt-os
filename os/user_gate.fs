[<AutoOpen>]
module UserGate

// Address-space construction, initial register state and page-table release,
// shared by os/user_process.fs and os/usermode.fs. The pure-OS manifests get
// the same names from os/usermode_minimal.fs instead of this file.

open UmSection

let umNewTable () : KPtr =
    let page = umTryNewPage ()
    if page = kptrNull then kernelPanic "ring-3 page allocation failed"
    page

let umMapUserPage (root: KPtr) (va: UserVa) (page: PAddr) (flags: int64) : unit =
    if not (umTryMapUserPage root va page flags) then kernelPanic "ring-3 page mapping failed"

/// Map the canonical global RO kernel clock page at `ClockPage.clockPageVa`
/// with strict RO+USER+NX+LOAN permissions (Present=1, Write=0, User=1, NX=1).
let umMapClockPage (root: KPtr) : bool =
    if root = kptrNull || not (ClockPage.isReady ()) then false
    else
        let va = ClockPage.clockPageVa * 1L<userva>
        let existing = umLeafSlot root va
        if existing <> kptrNull && kRd64 existing 0<bytes> &&& 1L <> 0L then
            ClockPage.isStrictReadOnlyUserNxPte (kRd64 existing 0<bytes>)
        else
            let ok = umTryMapUserPage root va (ClockPage.framePaddr ()) ClockPage.clockRoNxFlags
            if not ok then false
            else
                let slot = umLeafSlot root va
                slot <> kptrNull && ClockPage.isStrictReadOnlyUserNxPte (kRd64 slot 0<bytes>)

/// Map a per-process RO status page (`win32_msg_seq`) at `ClockPage.procStatusPageVa`
/// with strict RO+USER+NX+LOAN permissions (freed explicitly on process teardown).
let umMapProcStatusPage (root: KPtr) (statusPage: KPtr) : bool =
    if root = kptrNull || statusPage = kptrNull then false
    else
        let va = ClockPage.procStatusPageVa * 1L<userva>
        let ok = umTryMapUserPage root va (paddrOfKva statusPage) ClockPage.clockRoNxFlags
        if not ok then false
        else
            let slot = umLeafSlot root va
            slot <> kptrNull && ClockPage.isStrictReadOnlyUserNxPte (kRd64 slot 0<bytes>)

let internal umAddressSpacePages () : int =
    2 + (if pageLowWindowActive () then 1 else 0) + (if pageLowActive () then 1 else 0)

let private umSyncLowPd2 (kpd2: KPtr) (upd2: KPtr) : unit =
    for j in 0 .. pageLowFirstPde - 1 do
        let off = (j * 8) * 1<bytes>
        if kRd64 upd2 off &&& 4L = 0L then
            kWr64 upd2 off (kRd64 kpd2 off &&& ~~~4L)

let private umSyncLowPd2Split (kpd2Entry: int64) (upd2: KPtr) : unit =
    let physBase = kpd2Entry &&& 0x000FFFFFC0000000L
    let flags = (kpd2Entry &&& 0xFFF000000000007BL) ||| 0x80L
    for j in 0 .. pageLowFirstPde - 1 do
        let off = (j * 8) * 1<bytes>
        if kRd64 upd2 off &&& 4L = 0L then
            kWr64 upd2 off ((physBase + (int64 j <<< 21)) ||| flags)

// Copy only supervisor mappings. PML4[1] remains private, so its user
// entries can coexist with kernel mappings in the rest of that PDPT.
// When PML4[0] low-VA windows are active, PML4[0] also owns a private PDPT
// (and PDPT[2] owns a private PD) so user mappings stay out of supervisor slots.
let umSyncSupervisorMappings (kernel: KPtr) (user: KPtr) : unit =
    if not ArchHw.isArm64 then
        for i in 2 .. 255 do
            let off = (i * 8) * 1<bytes>
            let supervisor = kRd64 kernel off &&& ~~~4L
            if kRd64 user off &&& 4L = 0L then kWr64 user off supervisor
            elif supervisor &&& 1L <> 0L then kernelPanic "ring-3 mapping conflicts with supervisor"
        let ke0 = kRd64 kernel 0<bytes>
        let ue0 = kRd64 user 0<bytes>
        if ke0 &&& 1L <> 0L && ue0 &&& (0x87L ||| umLoan) = 7L then
            let kp0 = kvaOfPaddr (paddrOf (ke0 &&& umPageAddressMask))
            let up0 = kvaOfPaddr (paddrOf (ue0 &&& umPageAddressMask))
            for i in 0 .. 511 do
                let off = (i * 8) * 1<bytes>
                if i = 2 && pageLowActive () then
                    let k2 = kRd64 kp0 off
                    let u2 = kRd64 up0 off
                    if k2 &&& 1L <> 0L && u2 &&& (0x87L ||| umLoan) = 7L then
                        let upd2 = kvaOfPaddr (paddrOf (u2 &&& umPageAddressMask))
                        if k2 &&& 0x80L <> 0L then umSyncLowPd2Split k2 upd2
                        else umSyncLowPd2 (kvaOfPaddr (paddrOf (k2 &&& umPageAddressMask))) upd2
                elif not (pageFixedExePdpt i) && kRd64 up0 off &&& 4L = 0L then
                    kWr64 up0 off (kRd64 kp0 off &&& ~~~4L)
        let ke = kRd64 kernel 8<bytes>
        let ue = kRd64 user 8<bytes>
        if ke &&& 1L <> 0L && ue &&& 1L <> 0L then
            let kp = kvaOfPaddr (paddrOf (ke &&& umPageAddressMask))
            let up = kvaOfPaddr (paddrOf (ue &&& umPageAddressMask))
            for i in 1 .. 511 do
                let off = (i * 8) * 1<bytes>
                if not (pageSparsePdpt i) && kRd64 up off &&& 4L = 0L then
                    kWr64 up off (kRd64 kp off &&& ~~~4L)

let internal umTryCreateAddressSpace () : KPtr =
    let root = umTryNewPage ()
    if root = kptrNull then kptrNull
    else
        let pdpt = umTryNewPage ()
        if pdpt = kptrNull then
            pageFreeK root
            kptrNull
        elif ArchHw.isArm64 then
            // ARM64 executes x86_64 Ring-3 guests through pure-F# DBT + software PML4.
            // Never copy ARM64 Stage-1 L1 entries into the x86_64 guest PML4.
            kWr64 root 8<bytes> (int64 (paddrOfKva pdpt) ||| 7L)
            root
        else
            let kernel = kvaOfPaddr (addressSpaceCurrent ())
            if pageLowWindowActive () then
                let pdpt0 = umTryNewPage ()
                if pdpt0 = kptrNull then
                    pageFreeK pdpt
                    pageFreeK root
                    kptrNull
                elif pageLowActive () then
                    let pd2 = umTryNewPage ()
                    if pd2 = kptrNull then
                        pageFreeK pdpt0
                        pageFreeK pdpt
                        pageFreeK root
                        kptrNull
                    else
                        kWr64 pdpt0 16<bytes> (int64 (paddrOfKva pd2) ||| 7L)
                        kWr64 root 0<bytes> (int64 (paddrOfKva pdpt0) ||| 7L)
                        kWr64 root 8<bytes> (int64 (paddrOfKva pdpt) ||| 7L)
                        umSyncSupervisorMappings kernel root
                        root
                else
                    kWr64 root 0<bytes> (int64 (paddrOfKva pdpt0) ||| 7L)
                    kWr64 root 8<bytes> (int64 (paddrOfKva pdpt) ||| 7L)
                    umSyncSupervisorMappings kernel root
                    root
            else
                kWr64 root 0<bytes> (kRd64 kernel 0<bytes> &&& ~~~4L)
                kWr64 root 8<bytes> (int64 (paddrOfKva pdpt) ||| 7L)
                umSyncSupervisorMappings kernel root
                root

let umCreateAddressSpace () : KPtr =
    let root = umTryCreateAddressSpace ()
    if root = kptrNull then kernelPanic "ring-3 address space allocation failed"
    root

let internal umInitState (state: KPtr) (root: PAddr) (entry: UserVa) (sp: int64) (arg: int64) =
    fpuDropOwner state
    kWr64 state 40<bytes> arg // initial RDI, SysV first argument
    kWr64 state 56<bytes> sp
    kWr64 state 128<bytes> (int64 entry)
    kWr64 state 136<bytes> 0x202L
    kWr64 state 144<bytes> 0x33L
    kWr64 state 152<bytes> 0x2BL
    kWr16 state 176<bytes> 0x037F
    kWr32 state 200<bytes> 0x1F80
    ring3SetCr3 state root

// A borrowed leaf or subtree belongs to the issuing address space.
// Release what a table owns, but not the table. Counts the pages that the
// allocator took back.
let rec internal releaseUserEntries (table: KPtr) (level: int) : int =
    let mutable freed = 0
    for i in 0 .. 511 do
        let entry = kRd64 table ((i * 8) * 1<bytes>)
        if entry &&& (umLoan ||| 5L) = 5L then
            let child = kvaOfPaddr (paddrOf (entry &&& umPageAddressMask))
            if level > 1 then
                if entry &&& 0x80L <> 0L then kernelPanic "ring-3 large page ownership"
                freed <- freed + releaseUserEntries child (level - 1)
            if pageTryFreeK child then freed <- freed + 1
    freed

let internal releaseUserPages (table: KPtr) (level: int) : int =
    if level = 4 && table <> kptrNull then
        let rootPa = paddrOfKva table
        pcidFreeSpace rootPa
        ring3NotifyFreeSpace rootPa
    let freed = releaseUserEntries table level
    if pageTryFreeK table then freed + 1 else freed

let umFreeUserTable table level = releaseUserPages table level |> ignore

// ---- private AP view of a frozen application root ----
//
// Two CPUs must not share a top level whose supervisor entries either may
// refresh. The AP gets its own PML4 and PDPT; everything below is a loan.
// The trusted holder:
//   - passes only a prepared delegated application root, whose directory is
//     already filtered, never the executive's or engine's child tables;
//   - keeps the lease, that root, its loans and all its mappings frozen until
//     both gates are quiescent and the AP has restored its kernel CR3;
//   - charges two worker pages for each borrow, and runs
//     umSyncSupervisorMappings on it before the AP enters it.

// A present user table with exactly these RW, large and loan bits. Accessed
// and dirty bits do not matter.
let private umPairEntry (entry: int64) (flags: int64) : bool =
    entry &&& (0x87L ||| umLoan) = flags && entry &&& umPageAddressMask <> 0L

/// Free the private pages, and no loan. Only after quiescence.
let internal umReleasePairRoot (borrow: KPtr) : unit =
    let upper = if borrow = kptrNull then 0L else kRd64 borrow 8<bytes>
    if not (umPairEntry upper 7L) then kernelPanic "ring-3 pair root changed"
    let phys = paddrOfKva borrow
    pcidFreeSpace phys
    if ArchHw.isArm64 then ring3NotifyFreeSpace phys
    let pdpt = kvaOfPaddr (paddrOf (upper &&& umPageAddressMask))
    let lower = kRd64 borrow 0<bytes>
    if umPairEntry lower 7L then
        let pdpt0 = kvaOfPaddr (paddrOf (lower &&& umPageAddressMask))
        let pd2e = kRd64 pdpt0 16<bytes>
        if umPairEntry pd2e 7L then
            if not (pageTryFreeK (kvaOfPaddr (paddrOf (pd2e &&& umPageAddressMask)))) then
                kernelPanic "ring-3 pair root ownership"
        if not (pageTryFreeK pdpt0) then kernelPanic "ring-3 pair root ownership"
    if not (pageTryFreeK pdpt) || not (pageTryFreeK borrow) then kernelPanic "ring-3 pair root ownership"

/// Null, with nothing allocated, if memory is short or the source is malformed.
let internal umTryBorrowPairRoot (root: KPtr) : KPtr =
    let upper = if root = kptrNull then 0L else kRd64 root 8<bytes>
    if not (umPairEntry upper 7L) then kptrNull
    else
        let source = kvaOfPaddr (paddrOf (upper &&& umPageAddressMask))
        let directory = kRd64 source 0<bytes>
        // KUSER_SHARED_DATA or private PML4[0] PDPT. A supervisor entry is not
        // borrowed: the new root has the kernel's own.
        let shared = kRd64 root 0<bytes>
        let lowOwned = pageLowWindowActive () && umPairEntry shared 7L
        let lent = not lowOwned && shared &&& 5L = 5L
        if not (umPairEntry directory 7L) || (lent && not (umPairEntry (shared ||| 2L) (umLoan ||| 7L))) then kptrNull
        else
            let borrow = umTryCreateAddressSpace ()
            if borrow = kptrNull then kptrNull
            else
                let pdpt = kvaOfPaddr (paddrOf (kRd64 borrow 8<bytes> &&& umPageAddressMask))
                let mutable ok = true
                if lowOwned then
                    let b0 = kRd64 borrow 0<bytes>
                    if not (umPairEntry b0 7L) then ok <- false
                    else
                        let src0 = kvaOfPaddr (paddrOf (shared &&& umPageAddressMask))
                        let dst0 = kvaOfPaddr (paddrOf (b0 &&& umPageAddressMask))
                        let ksd = kRd64 src0 8<bytes>
                        if ksd &&& 5L = 5L then
                            if umPairEntry (ksd ||| 2L) (umLoan ||| 7L) then kWr64 dst0 8<bytes> ksd
                            else ok <- false
                        if ok && pageLowActive () then
                            let src2 = kRd64 src0 16<bytes>
                            let dst2 = kRd64 dst0 16<bytes>
                            if not (umPairEntry src2 7L && umPairEntry dst2 7L) then ok <- false
                            else
                                let spd = kvaOfPaddr (paddrOf (src2 &&& umPageAddressMask))
                                let dpd = kvaOfPaddr (paddrOf (dst2 &&& umPageAddressMask))
                                for j in pageLowFirstPde .. pageLowFirstPde + pageLowPdeCount - 1 do
                                    let off = (j * 8) * 1<bytes>
                                    let e = kRd64 spd off
                                    if umPairEntry e (umLoan ||| 7L) then kWr64 dpd off e
                                    elif e <> 0L then ok <- false
                        if ok && pageFixedExeActive () then
                            let src5 = kRd64 src0 40<bytes>
                            if umPairEntry src5 (umLoan ||| 7L) then kWr64 dst0 40<bytes> src5
                            elif src5 <> 0L then ok <- false
                elif lent then
                    if umPairEntry (kRd64 borrow 0<bytes>) 7L then ok <- false
                    else kWr64 borrow 0<bytes> shared
                kWr64 pdpt 0<bytes> (directory ||| umLoan)
                for i in int ((pageSparseBase >>> 30) &&& 511L) .. int (((pageSparseLimit - 1L) >>> 30) &&& 511L) do
                    // Inactive slots hold supervisor mappings, not loans.
                    if pageSparsePdpt i then
                        let off = (i * 8) * 1<bytes>
                        let entry = kRd64 source off
                        if umPairEntry entry (umLoan ||| 7L) then kWr64 pdpt off entry
                        elif entry <> 0L then ok <- false
                if ok then borrow
                else
                    umReleasePairRoot borrow
                    kptrNull
