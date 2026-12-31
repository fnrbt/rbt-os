// The kernel build of os/nt_sparse.fs: the real page allocator, PCI table and
// window ownership over the software MMU in vheap_host.fs.
//   dotnet fsi --define:ADDR64 --define:RBT scripts/test_nt_sparse_mmu.fsx
#load "../os/rbt_prelude.fs" "vheap_host.fs"
#load "../os/rc_attrs.fs" "../os/units.fs" "../os/raw.fs" "../os/addr.fs" "../os/arch/x64/hw.fs" "../os/arch/x64/pci.fs" "../os/time.fs" "../os/hw.fs"
#load "../os/mem.fs" "../os/arch/x64/stubs.fs" "../os/rt_str.fs" "../os/base.fs" "../os/arch/x64/cpuinfo.fs" "../os/rt_boot.fs" "../os/arch/x64/boot.fs"
#load "../os/pci.fs" "../os/ioapic.fs" "../os/page_scalar.fs" "../os/page.fs" "../os/arch/x64/mmu.fs" "../os/arch/x64/irq.fs" "../os/dev.fs" "../os/rt.fs" "../os/arch/x64/cpu.fs"
#load "../os/pci_enum.fs" "../os/um_section.fs" "../os/nt_sparse.fs"

let mutable checks = 0
let equal name (expected: 'a) (actual: 'a) =
    checks <- checks + 1
    if expected <> actual then failwithf "FAIL: %s: expected %A, got %A" name expected actual
let check name cond = equal name true cond

let put32 (address: int) (value: int) = System.BitConverter.GetBytes(value).CopyTo(ram, address)
let put64 (address: int) (value: int64) = System.BitConverter.GetBytes(value).CopyTo(ram, address)

// ---- bring-up, once: the PCI table and runtime area cannot be rebuilt --------

// Config space for bus 0, in low RAM that the allocator never uses.
let ecam = 0x800000
let ecamBytes = 0x100000
let config dev off = ecam + (dev <<< 15) + off
let addDevice dev header =
    Array.fill ram (config dev 0) 4096 0uy
    put32 (config dev 0) 0x12348086
    put32 (config dev 0x0C) (header <<< 16)
let host, endpoint, bridge, cardbus = 0, 1, 2, 3

boot ()
rtMemoryInit (pageInit ())
Array.fill ram ecam ecamBytes 0xFFuy
List.iteri addDevice [ 0; 0; 1; 2 ]
hwSetEcam (paddrOf (int64 ecam)) 0
pciEnumInit ()
equal "enumerated header kinds" [ 0; 0; 1; 2 ] (List.init (pciCount ()) pciHdrOf)
equal "nothing was dropped" 0 pciTabFull

let image = Array.copy ram
let restore () =
    Array.blit image 0 ram 0 ramBytes
    for t in tlb do t.Clear()

/// Bring-up state again, after a pageInit that saw these extra (type, address,
/// pages) descriptors. pageInit resets the window; restoring afterwards keeps
/// the pages that it returned to the pool.
let reboot (extra: (int * int64 * int64) list) =
    restore ()
    for i, (kind, phys, pages) in List.indexed extra do
        let d = 0x1000 + (i + 1) * 48
        put64 d (int64 kind)
        put64 (d + 8) phys
        put64 (d + 24) pages
    put64 0x3058 (int64 (1 + extra.Length))
    pageInit () |> ignore
    restore ()

// Firmware that identity-maps all of PML4[1] with 1 GiB supervisor leaves.
let firmwarePdpt = 0x8000
let firmwareEntry i = (0x8000000000L + int64 i * 0x40000000L) ||| 0x83L
let mapFirmware () =
    for i in 0 .. 511 do put64 (firmwarePdpt + i * 8) (firmwareEntry i)
    put64 (int cr3 + 8) (int64 firmwarePdpt ||| 3L)
let firmwareIntact () =
    Seq.forall (fun i -> phys64 (int64 (firmwarePdpt + i * 8)) = firmwareEntry i) (seq { 0 .. 511 })

let window = [ 4 .. 11 ]
let active () = List.filter pageSparsePdpt [ -1 .. 512 ]

// ---- activation ---------------------------------------------------------------

let bar dev index value = put32 (config dev (0x10 + index * 4)) value
let decides name expected setup =
    reboot []
    setup ()
    let before = Array.sub ram ecam ecamBytes
    equal (name + ": inactive before enable") [] (active ())
    NtSparse.enable ()
    equal name (if expected then window else []) (active ())
    check (name + ": configuration space is unchanged") (before = Array.sub ram ecam ecamBytes)

let bar64 dev index (address: int64) =
    bar dev index (int (address &&& 0xFFFFFFF0L) ||| 0xC)
    bar dev (index + 1) (int (address >>> 32))

decides "no BARs" true ignore
decides "broad firmware mapping" true mapFirmware
decides "unassigned 64-bit BAR" true (fun () -> bar64 endpoint 0 0L)
decides "64-bit BAR at the base" false (fun () -> bar64 endpoint 0 pageSparseBase)
decides "64-bit BAR in the first function" false (fun () -> bar64 host 2 0x8200000000L)
decides "last page of the window" false (fun () -> bar64 endpoint 0 (pageSparseLimit - 4096L))
decides "last BAR pair" false (fun () -> bar64 endpoint 4 0x8200000000L)
decides "odd BAR pair" false (fun () ->
    bar endpoint 0 0xFE000000
    bar64 endpoint 1 0x8200000000L)
decides "BAR that could span the window" false (fun () -> bar64 endpoint 0 0x8000000000L)
decides "BAR in the gap below" true (fun () -> bar64 endpoint 0 0x8080000000L)
decides "BAR at the limit" true (fun () -> bar64 endpoint 0 pageSparseLimit)
decides "I/O BAR is not half of a pair" true (fun () ->
    bar endpoint 0 0xC001
    bar endpoint 1 0x82)
decides "32-bit BAR is not half of a pair" true (fun () ->
    bar endpoint 0 0xFE000000
    bar endpoint 1 0x82)
// The high half 0x84 would look like the low half of another 64-bit BAR.
decides "a high half is not decoded again" true (fun () ->
    bar64 endpoint 0 0x8400000000L
    bar endpoint 2 0x82)
decides "a pair cannot leave the endpoint BARs" true (fun () -> bar64 endpoint 5 0x8200000000L)
decides "bridge BAR" false (fun () -> bar64 bridge 0 0x8200000000L)
decides "bridge registers after its two BARs" true (fun () -> bar64 bridge 2 0x8200000000L)
decides "CardBus header" true (fun () -> bar64 cardbus 0 0x8200000000L)
decides "truncated PCI table" false (fun () -> pciTabFull <- 1)
pciTabFull <- 0
decides "supervisor mapping before enable" false (fun () ->
    equal "early mapping" 1 (pageMapIdentity4kP (paddrOf 0x8200000000L)))
NtSparse.enable ()
equal "a refusal is final" [] (active ())

reboot [ 11, 0x8200000000L, 1L ]
NtSparse.enable ()
equal "firmware MMIO descriptor" [] (active ())

// ---- private roots --------------------------------------------------------------

let at index = index * 8<bytes>
let tableOf (entry: int64) = kvaOfPaddr (paddrOf (entry &&& 0x000FFFFFFFFFF000L))
let link (k: KPtr) = int64 (paddrOfKva k) ||| 7L
let loan = 0x200L
let nx = 1L <<< 63

// Mirrors of os/usermode.fs, which has no host build: umSyncSupervisorMappings,
// umTryCreateAddressSpace, ntOwnedPages and releaseUserPages.
let sync (user: KPtr) =
    let kernel = kvaOfPaddr (addressSpaceCurrent ())
    for i in 2 .. 255 do
        if kRd64 user (at i) &&& 4L = 0L then kWr64 user (at i) (kRd64 kernel (at i) &&& ~~~4L)
    let entry = kRd64 kernel (at 1)
    if entry &&& 1L <> 0L then
        let source, target = tableOf entry, tableOf (kRd64 user (at 1))
        for i in 1 .. 511 do
            if not (pageSparsePdpt i) && kRd64 target (at i) &&& 4L = 0L then
                kWr64 target (at i) (kRd64 source (at i) &&& ~~~4L)

let newRoot () =
    let root = UmSection.umTryNewPage ()
    let pdpt = UmSection.umTryNewPage ()
    kWr64 root (at 0) (kRd64 (kvaOfPaddr (addressSpaceCurrent ())) (at 0) &&& ~~~4L)
    kWr64 root (at 1) (link pdpt)
    sync root
    root

let rec ownedPages table level =
    let mutable total = 1
    for i = 0 to 511 do
        let entry = kRd64 table (at i)
        if entry &&& (loan ||| 5L) = 5L then
            total <- total + (if level > 1 then ownedPages (tableOf entry) (level - 1) else 1)
    total

let rec releasePages table level =
    let mutable freed = 0
    for i = 0 to 511 do
        let entry = kRd64 table (at i)
        if entry &&& (loan ||| 5L) = 5L then
            if level > 1 then freed <- freed + releasePages (tableOf entry) (level - 1)
            else
                pageFreeK (tableOf entry)
                freed <- freed + 1
    pageFreeK table
    freed + 1

let entryOf root index = kRd64 (tableOf (kRd64 root (at 1))) (at index)
let setEntry root index value = kWr64 (tableOf (kRd64 root (at 1))) (at index) value

let windowPages = 0x200000
let rw, ro, na = 0, 1, 2
let sRw, sRo = 1, 2
let ok, conflict = 0, 2
let run space op start count protection =
    let opened = NtSparse.call space (0x20000000 ||| start)
    if opened <> 0 then opened
    else NtSparse.call space ((op <<< 24) ||| (protection <<< 21) ||| (count - 1))
let reserve space start count = run space 0x21 start count 0
let commit space start count protection = run space 0x22 start count protection
let protect space start count protection = run space 0x26 start count protection
let reserveCommit space start count protection = run space 0x28 start count protection
let fault space page = NtSparse.call space (0x25000000 ||| page)
let query space page = NtSparse.call space (0x27000000 ||| page)
let answer state run = 0x10000000 ||| (state <<< 21) ||| (run - 1)

let vaOf page = pageSparseBase + int64 page * 4096L

// As the fault path checks it: user-accessible at every level.
let leafOf root page =
    let slot = UmSection.umLeafSlot root (vaOf page * 1L<userva>)
    if slot = kptrNull then 0L else kRd64 slot 0<bytes>
let flagsOf root page = leafOf root page &&& (nx ||| loan ||| 7L)

/// Run with this root in CR3, then return to the kernel root.
let under (root: KPtr) f =
    let kernel = cr3
    cpuWriteCr3 (int64 (paddrOfKva root))
    try f () finally cpuWriteCr3 kernel
let load root va = under root (fun () -> ptrRead64 va)
let store root va value = under root (fun () -> ptrWrite64 va value)
let unmapped root va =
    under root (fun () ->
        try
            ptrRead8 va |> ignore
            false
        with PageFault a -> a = va)

// ---- inactive window: supervisor entries are shared and nothing is reserved ----

for firmware in [ false; true ] do
    let name text = sprintf "inactive, firmware mapping %b: %s" firmware text
    reboot []
    if firmware then mapFirmware ()
    let before = pageFreeCount ()
    let root, app = newRoot (), newRoot ()
    let counter = NtSparse.budget 100
    let space = NtSparse.create root counter
    let entries = List.map (if firmware then firmwareEntry else fun _ -> 0L) window
    equal (name "reserve first page") conflict (reserve space 0 1)
    equal (name "reserve last page") conflict (reserve space (windowPages - 1) 1)
    equal (name "reserve and commit") conflict (reserveCommit space 0 1 rw)
    equal (name "fault") conflict (fault space 0)
    equal (name "charge") 0 (NtSparse.charged counter)
    NtSparse.alias root app true
    NtSparse.alias root app false
    equal (name "child entries") entries (List.map (entryOf root) window)
    equal (name "application entries") entries (List.map (entryOf app) window)
    NtSparse.retire space
    equal (name "two pages for each root") (2, 2) (releasePages app 4, releasePages root 4)
    equal (name "no leaked pages") before (pageFreeCount ())

// ---- active window under a broad firmware mapping ----

reboot []
mapFirmware ()
NtSparse.enable ()
equal "window active" window (active ())
equal "the kernel cannot map into it" 0 (pageMapIdentity4kP (paddrOf pageSparseBase))
let initial = pageFreeCount ()
let root = newRoot ()
let counter = NtSparse.budget (windowPages + 100)
let space = NtSparse.create root counter
equal "private window starts empty" (List.replicate 8 0L) (List.map (entryOf root) window)
equal "supervisor neighbours are shared" [ firmwareEntry 3; firmwareEntry 12 ] (List.map (entryOf root) [ 3; 12 ])

let empty = pageFreeCount ()
equal "commit the whole window" ok (reserveCommit space 0 windowPages rw)
equal "commit takes no pages" empty (pageFreeCount ())

// The allocator hands out the lowest free pages, so these come back first.
let dirty = List.init 6 (fun _ -> pageAllocK ())
for page in dirty do
    for i in 0 .. 511 do kWr64 page (at i) -1L
for page in dirty do pageFreeK page

let last = windowPages - 1
let lastWord = pageSparseLimit - 8L
check "first page is not mapped yet" (unmapped root pageSparseBase)
equal "fault the first page" ok (fault space 0)
equal "fault the last page" ok (fault space last)
equal "two frames, each with two tables" (empty - 6) (pageFreeCount ())
for name, page in [ "first", 0; "last", last ] do
    equal (name + " page is private, writable user data without execute") (nx ||| 7L) (flagsOf root page)
    equal (name + " page: the MMU finds the same leaf") (leafOf root page) (under root (fun () -> walk (vaOf page)))
    check (name + " page starts zero")
        (under root (fun () -> Seq.forall (fun i -> ptrRead64 (vaOf page + int64 i * 8L) = 0L) (seq { 0 .. 511 })))
check "distinct frames" (tableOf (leafOf root 0) <> tableOf (leafOf root last))
store root pageSparseBase 11L
store root lastWord 22L
equal "contents through the private root" (11L, 22L) (load root pageSparseBase, load root lastWord)
equal "contents in the frame" 22L (kRd64 (tableOf (leafOf root last)) (at 511))
check "neighbouring page is absent" (unmapped root (vaOf 1))
check "no user mapping past the limit" (UmSection.umLeafSlot root (pageSparseLimit * 1L<userva>) = kptrNull)

// Recommit changes present leaves in place.
let frame = tableOf (leafOf root 0)
let charge = NtSparse.charged counter
for name, protection, flags in [ "read-only", ro, nx ||| 5L; "no access", na, 0L; "writable", rw, nx ||| 7L ] do
    equal ("recommit " + name) ok (commit space 0 1 protection)
    equal ("recommit " + name + ": leaf") flags (flagsOf root 0)
    equal ("recommit " + name + ": same frame") frame (tableOf (leafOf root 0))
    equal ("recommit " + name + ": hidden from the MMU") (protection = na) (unmapped root pageSparseBase)
equal "recommit keeps contents" 11L (load root pageSparseBase)
equal "recommit is not charged" charge (NtSparse.charged counter)

// A fault between the two words of a request.
equal "open a request" ok (NtSparse.call space 0x20000005)
equal "fault inside it" ok (fault space 1)
equal "finish the request" ok (NtSparse.call space ((0x26 <<< 24) ||| (ro <<< 21)))
equal "it applied to its own page" (answer sRo 1) (query space 5)
equal "and not to the faulted page" (answer sRw 4) (query space 1)

// ---- aliases ----

let supervisor = 0x123003L
let gib = 1 <<< 18
let app = newRoot ()
setEntry app 5 supervisor
equal "populate under the application's supervisor entry" ok (fault space gib)
NtSparse.alias root app true
let borrowed () = List.filter (fun i -> entryOf app i &&& loan <> 0L) window
equal "only populated, vacant entries are borrowed" [ 4; 11 ] (borrowed ())
for i in borrowed () do equal "a loan of the child's directory" (entryOf root i ||| loan) (entryOf app i)
equal "application supervisor entry kept" supervisor (entryOf app 5)
sync app
equal "supervisor sync leaves the loans" [ 4; 11 ] (borrowed ())
equal "same contents" (11L, 22L) (load app pageSparseBase, load app lastWord)
store app pageSparseBase 33L
equal "application stores reach the child" 33L (load root pageSparseBase)
equal "fault another page of a borrowed directory" ok (fault space 2)
equal "visible without a new alias" 0L (load app (vaOf 2))
equal "fault a page of a new directory" ok (fault space (2 * gib))
check "not visible yet" (unmapped app (vaOf (2 * gib)))
NtSparse.alias root app true
equal "visible after the next alias" 0L (load app (vaOf (2 * gib)))
equal "loans are not owned" 2 (ownedPages app 4)

// A supervisor entry in the child is neither used, replaced nor lent.
setEntry root 7 supervisor
equal "fault over a child supervisor entry" conflict (fault space (3 * gib))
NtSparse.alias root app true
equal "child supervisor entry kept" supervisor (entryOf root 7)
equal "and not exposed" 0L (entryOf app 7)

NtSparse.alias root app false
equal "withdrawn" [] (borrowed ())
check "no longer mapped" (unmapped app pageSparseBase && unmapped app lastWord)
equal "supervisor entry still kept" supervisor (entryOf app 5)
equal "the child keeps its pages" (33L, 22L) (load root pageSparseBase, load root lastWord)

let otherRoot = newRoot ()
let other = NtSparse.create otherRoot counter
setEntry otherRoot 7 supervisor
equal "reserve across a supervisor entry" conflict (reserve other (3 * gib - 2) (gib + 4))
equal "reserve over a supervisor entry" conflict (reserve other (3 * gib) 1)
equal "reserve up to a supervisor entry" ok (reserve other (3 * gib - 2) 2)
equal "reserve past a supervisor entry" ok (reserve other (4 * gib) 1)
equal "supervisor entry untouched" supervisor (entryOf otherRoot 7)

// ---- teardown ----

// Releasing an application must not free what it borrowed.
NtSparse.alias root app true
equal "application releases its two tables" 2 (releasePages app 4)
equal "borrowed pages survive it" (33L, 22L) (load root pageSparseBase, load root lastWord)
equal "hide a present page" ok (protect space 0 1 na)
let owned = ownedPages root 4
NtSparse.retire space
equal "released pages match the owned count" owned (releasePages root 4)
NtSparse.retire other
releasePages otherRoot 4 |> ignore
equal "charge refunded" 0 (NtSparse.charged counter)
equal "every page returned" initial (pageFreeCount ())
check "the firmware mapping was never written" (firmwareIntact ())

printfn "PASS: test_nt_sparse_mmu (%d checks)" checks
