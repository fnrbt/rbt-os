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

// Copy only supervisor mappings. PML4[1] remains private, so its user
// entries can coexist with kernel mappings in the rest of that PDPT.
// Fixed-address images can also own previously vacant PML4 slots. Never
// discard a private subtree (or expose a supervisor tree to user mode).
let umSyncSupervisorMappings (kernel: KPtr) (user: KPtr) : unit =
    for i in 2 .. 255 do
        let off = (i * 8) * 1<bytes>
        let supervisor = kRd64 kernel off &&& ~~~4L
        if kRd64 user off &&& 4L = 0L then kWr64 user off supervisor
        elif supervisor &&& 1L <> 0L then kernelPanic "ring-3 mapping conflicts with supervisor"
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
        else
            let kernel = kvaOfPaddr (addressSpaceCurrent ())
            kWr64 root 0<bytes> (kRd64 kernel 0<bytes> &&& ~~~4L)
            kWr64 root 8<bytes> (int64 (paddrOfKva pdpt) ||| 7L)
            umSyncSupervisorMappings kernel root
            root

let umCreateAddressSpace () : KPtr =
    let root = umTryCreateAddressSpace ()
    if root = kptrNull then kernelPanic "ring-3 address space allocation failed"
    root

let internal umInitState (state: KPtr) (root: PAddr) (entry: UserVa) (sp: int64) (arg: int64) =
    kWr64 state 40<bytes> arg // initial RDI, SysV first argument
    kWr64 state 56<bytes> sp
    kWr64 state 128<bytes> (int64 entry)
    kWr64 state 136<bytes> 0x202L
    kWr64 state 144<bytes> 0x23L
    kWr64 state 152<bytes> 0x1BL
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
    let freed = releaseUserEntries table level
    if pageTryFreeK table then freed + 1 else freed

let umFreeUserTable table level = releaseUserPages table level |> ignore
