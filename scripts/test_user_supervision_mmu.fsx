// The kernel build of delegated supervision in os/user_process.fs: real page tables from
// the real allocator, over the software MMU in vheap_host.fs. Checks that the pages charged
// to a child are the pages it takes, and that teardown frees each once and no loan.
//   dotnet fsi --define:ADDR64 --define:RBT scripts/test_user_supervision_mmu.fsx
#load "../os/rbt_prelude.fs" "vheap_host.fs"
#load "../os/rc_attrs.fs" "../os/units.fs" "../os/raw.fs" "../os/addr.fs" "../os/arch/x64/hw.fs" "../os/arch/x64/pci.fs" "../os/time.fs" "../os/hw.fs"
#load "../os/mem.fs" "../os/arch/x64/stubs.fs" "../os/rt_str.fs" "../os/base.fs" "../os/arch/x64/cpuinfo.fs" "../os/rt_boot.fs" "../os/arch/x64/boot.fs"
#load "../os/pci.fs" "../os/ioapic.fs" "../os/page_scalar.fs" "../os/page.fs" "../os/arch/x64/mmu.fs" "../os/arch/x64/irq.fs" "../os/dev.fs" "../os/rt.fs" "../os/arch/x64/cpu.fs"
#load "../os/ipc.fs" "../os/rt_heap.fs" "../os/proc.fs"
#load "../os/um_section.fs" "../os/user_gate.fs" "../os/user_process.fs" "../os/ring_link.fs"

open Units
open Addr
open Page
open UserProcess

let mutable checks = 0
let equal name (expected: 'a) (actual: 'a) =
    checks <- checks + 1
    if expected <> actual then failwithf "FAIL: %s: expected %A, got %A" name expected actual
let check name cond = equal name true cond

let expectOk name res =
    checks <- checks + 1
    match res with
    | Ok v -> v
    | Error e -> failwithf "FAIL: %s (unexpected Error %A)" name e
let expectErr name expected res =
    match res with
    | Error e -> equal name expected e
    | Ok _ -> failwithf "FAIL: %s: expected Error %A, got Ok" name expected

boot ()
rtMemoryInit (pageInit ())
pageEnableSparse true
equal "the sparse window is active" [ 4 .. 11 ] (List.filter pageSparsePdpt [ -1 .. 512 ])

let entry index = index * 8<bytes>
let tableOf (raw: int64) = kvaOfPaddr (paddrOf (raw &&& UmSection.umPageAddressMask))
let link (k: KPtr) = int64 (paddrOfKva k) ||| 7L
let used (child: DelegatedChild) = let struct (pages, _) = delegatedChildPages child in pages

/// Pages that leave the allocator while `run` runs.
let taking run =
    let before = pageFreeCount ()
    let result = run ()
    before - pageFreeCount (), result

// ---- fixture: two targets, each with one mapped frame --------------------------

let va = umUserWindowBase + 0x1400000L<userva>
let newTarget marker =
    let root = UserGate.umTryCreateAddressSpace ()
    let frame = UmSection.umTryNewPage ()
    kWr64 frame 0<bytes> marker
    check "map target frame" (UmSection.umTryMapUserPage root va (paddrOfKva frame) (UmSection.umNx ||| 7L))
    root

let start = pageFreeCount ()
let targetA, targetB = newTarget 0xAAAAL, newTarget 0xBBBBL
let marker root =
    let slot = UmSection.umLeafSlot root va
    if slot = kptrNull then 0L else kRd64 (tableOf (kRd64 slot 0<bytes>)) 0<bytes>
let targetsIntact name =
    equal name (0xAAAAL, 0xBBBBL) (marker targetA, marker targetB)

/// Borrow the target's page directory whole, as the engine borrows page tables.
let borrow target child =
    let source = tableOf (kRd64 target 8<bytes>)
    let own = tableOf (kRd64 (delegatedChildRoot child) 8<bytes>)
    kWr64 own (entry 0) (kRd64 source (entry 0) ||| UmSection.umLoan)

let owner = (createSupervisionOwner 2 4).Value
let holder = openDelegatedSupervisor (leaseSupervision owner).Value
let serialA = delegateChild owner targetA 2
let serialB = delegateChild owner targetB 2
check "delegated" (serialA <> 0L && serialB <> 0L)
let idle = pageFreeCount ()

// ---- charges equal allocations -------------------------------------------------

let rootPages, a = taking (fun () -> expectOk "child A" (spawnDelegatedChild holder targetA))
equal "root charge" rootPages (used a)
let rootPagesB, b = taking (fun () -> expectOk "child B" (spawnDelegatedChild holder targetB))
equal "root charge B" rootPagesB (used b)
let threadPages, a1 = taking (fun () -> expectOk "A1" (spawnDelegatedThread a))
equal "thread charge" (rootPages + threadPages) (used a)
let a2 = expectOk "A2" (spawnDelegatedThread a)
let b1 = expectOk "B1" (spawnDelegatedThread b)
equal "everything taken is charged" (idle - pageFreeCount ()) (used a + used b)
let struct (reserved, limit) = delegatedSupervisorPages holder
check "within the holder's bound" (idle - pageFreeCount () <= reserved && reserved <= limit)

let denied, _ = taking (fun () -> expectErr "thread budget" BudgetExceeded (spawnDelegatedThread a))
equal "a denied thread takes no page" 0 denied

let retired, _ = taking (fun () -> retireDelegatedThread a1)
equal "retirement frees its page" -threadPages retired
// The freed page may already belong to someone else.
let reused = pageAllocK ()
let again, _ = taking (fun () -> retireDelegatedThread a1)
equal "a second retirement frees nothing" 0 again
pageFreeK reused
equal "refunded once" (idle - pageFreeCount ()) (used a + used b)

// ---- borrowed tables survive, and are freed once by their owner ----------------

borrow targetA a
borrow targetB b
check "the child sees the target's frame" (marker (delegatedChildRoot a) = 0xAAAAL && marker (delegatedChildRoot b) = 0xBBBBL)
equal "nothing was charged for a loan" (idle - pageFreeCount ()) (used a + used b)
equal "trap" 1L (trapDelegatedThread b1 1L true)

let charged = used a
let freed, _ = taking (fun () -> revokeDelegatedChild a)
equal "teardown frees exactly the charge" -charged freed
targetsIntact "targets survive teardown"
check "torn-down handles are null" (delegatedChildRoot a = kptrNull && delegatedThreadState a2 = kptrNull)
let recycled = Array.init charged (fun _ -> pageAllocK ())
let late, _ =
    taking (fun () ->
        revokeDelegatedChild a
        retireDelegatedThread a1
        retireDelegatedThread a2)
equal "late teardown frees nothing" 0 late
Array.iter pageFreeK recycled

check "sibling keeps its root and loan" (marker (delegatedChildRoot b) = 0xBBBBL)
check "sibling's reply reaches its registers"
    (replyDelegatedTrap b1 1L 0x55L && kRd64 (delegatedThreadState b1) 0<bytes> = 0x55L)
let struct (state, root) = delegatedExecution b1
check "sibling may run in its own root" (state = delegatedThreadState b1 && root = delegatedChildRoot b)

// ---- allocation failure ---------------------------------------------------------

/// Run with only `spare` free pages.
let starved spare run =
    let held = System.Collections.Generic.List<KPtr> ()
    while pageFreeCount () > spare do
        let n = max 1 ((pageFreeCount () - spare) / 2)
        let block = pageAllocContiguousK n
        if block = kptrNull then held.Add (pageAllocK ())
        else for i in 0 .. n - 1 do held.Add (kAdd block (i * 4096<bytes>))
    let result = taking run
    for page in held do pageFreeK page
    result

let struct (reservedBefore, _) = delegatedSupervisorPages holder
for spare in 0 .. rootPages - 1 do
    let lost, _ = starved spare (fun () -> expectErr "no memory for a root" BackendError (spawnDelegatedChild holder targetA))
    equal "a failed root leaks nothing" 0 lost
let struct (reservedAfter, _) = delegatedSupervisorPages holder
equal "a failed root reserves nothing" reservedBefore reservedAfter
let retry = expectOk "a failed root leaves the target claimable" (spawnDelegatedChild holder targetA)
let lost, _ = starved 0 (fun () -> expectErr "no memory for a thread" BackendError (spawnDelegatedThread retry))
equal "a failed thread leaks nothing" 0 lost
equal "a failed thread is not charged" rootPages (used retry)
expectOk "thread after recovery" (spawnDelegatedThread retry) |> ignore
borrow targetA retry

// ---- withdrawal, close, and the owner's own release ------------------------------

equal "trap before withdrawal" 2L (trapDelegatedThread b1 2L true)
check "withdraw" (withdrawChild owner serialB)
check "no reply" (not (replyDelegatedTrap b1 2L 0x66L))
equal "registers untouched" 0x55L (kRd64 (delegatedThreadState b1) 0<bytes>)
check "no execution" (delegatedExecution b1 = struct (kptrNull, kptrNull))

closeDelegatedSupervisor holder
equal "close returns every child page" idle (pageFreeCount ())
targetsIntact "targets survive close"
let final = retireSupervisionOwner owner
check "the first owner balances" (supervisionBalanced final)
equal "its roots" (3L, 3L) (final.RootsCharged, final.RootsFreed)
// Three roots and four threads, and the cell.
equal "its pages" (int64 (3 * rootPages + 4 * threadPages + 1)) final.PagesCharged

// ---- the final account ------------------------------------------------------------
//
// One application as os/usermode.fs builds it: a link, a page directory that the root owns,
// the link's page table, an overlay, two threads and the worker's page.

let linkVa = 0x800c000000L<userva>
let peerVa = 0x8010000000L<userva>
let linkIndex = 96
let overlayIndex = 11

/// What the parts must add up to: root 2, link 36, directory, link table, overlay, two
/// thread states, cell.
let appPages = 2L + 36L + 1L + 1L + 1L + 2L + 1L

type App =
    { Owner: SupervisionOwner; Holder: DelegatedSupervisor; Serial: int64; Child: DelegatedChild
      First: DelegatedThread; Second: DelegatedThread
      AppEnd: RingLink.End; PeerEnd: RingLink.End; Overlay: KPtr; Worker: KPtr }

let build () =
    let owner = (createSupervisionOwner 1 2).Value
    let holder = openDelegatedSupervisor (leaseSupervision owner).Value
    let serial = delegateChild owner targetA 2
    let child = expectOk "app child" (spawnDelegatedChild holder targetA)
    let appEnd, peerEnd = (RingLink.create ()).Value
    accountDelegatedPages child RingLink.backingPages 0
    let root = delegatedChildRoot child
    let directory = UmSection.umTryNewPage ()
    kWr64 (tableOf (kRd64 root 8<bytes>)) (entry 0) (link directory)
    let bound, ok = taking (fun () -> RingLink.bind appEnd root linkVa)
    check "bind" (ok && RingLink.bind peerEnd targetA peerVa)
    equal "a bind adds one table" 1 bound
    check "at the link's own index" (kRd64 directory (entry linkIndex) &&& 1L <> 0L)
    accountDelegatedPages child 2 0
    let overlay = UmSection.umTryNewPage ()
    accountDelegatedPages child 1 0
    // Lent to the root, along with one of the target's own tables.
    kWr64 directory (entry overlayIndex) (link overlay ||| UmSection.umLoan)
    let source = tableOf (kRd64 (tableOf (kRd64 targetA 8<bytes>)) (entry 0))
    kWr64 directory (entry 10) (kRd64 source (entry 10) ||| UmSection.umLoan)
    check "the root sees the target's frame" (marker root = 0xAAAAL)
    let worker = UmSection.umTryNewPage ()
    accountSupervisionWorker holder 1 0
    { Owner = owner; Holder = holder; Serial = serial; Child = child
      First = expectOk "app thread 1" (spawnDelegatedThread child)
      Second = expectOk "app thread 2" (spawnDelegatedThread child)
      AppEnd = appEnd; PeerEnd = peerEnd; Overlay = overlay; Worker = worker }

/// The host's teardown, in its order: join the worker, then the link, overlay and root.
let destroy app =
    if pageTryFreeK app.Worker then accountSupervisionWorker app.Holder 0 1
    let first = RingLink.closeCounted app.AppEnd
    equal "the first end frees nothing" 0 first
    accountDelegatedPages app.Child 0 (first + RingLink.closeCounted app.PeerEnd)
    if pageTryFreeK app.Overlay then accountDelegatedPages app.Child 0 1
    revokeDelegatedChild app.Child
    closeDelegatedSupervisor app.Holder

// The peer end leaves its page table in the target, which is not the supervisor's.
let warm = build ()
destroy warm
check "the first run balances" (supervisionBalanced (retireSupervisionOwner warm.Owner))

// ---- a second CPU's private view of a frozen application root ----------------------
//
// Nothing executes here, so every root is quiescent.

let pairBefore = pageFreeCount ()
let pairApp = build ()
let appRoot = delegatedChildRoot pairApp.Child
let appPdpt = tableOf (kRd64 appRoot 8<bytes>)
let kernelRoot = kvaOfPaddr (addressSpaceCurrent ())
let words (table: KPtr) = Array.init 512 (fun i -> kRd64 table (entry i))
let appWords () = words appRoot, words appPdpt, words (tableOf (kRd64 appPdpt (entry 0)))
let appBefore = appWords ()
let kernelBefore = words kernelRoot
let mutable borrows = 0

/// Borrow, inspect and release, charging the worker as the holder must.
let withPair name inspect =
    let cost, pair = taking (fun () -> UserGate.umTryBorrowPairRoot appRoot)
    check (name + ": borrowed") (pair <> kptrNull)
    equal (name + ": two pages") 2 cost
    accountSupervisionWorker pairApp.Holder 2 0
    borrows <- borrows + 1
    inspect pair (tableOf (kRd64 pair 8<bytes>))
    let released, _ = taking (fun () -> UserGate.umReleasePairRoot pair)
    equal (name + ": releases only its two pages") -2 released
    accountSupervisionWorker pairApp.Holder 0 2

let refuses name =
    let cost, pair = taking (fun () -> UserGate.umTryBorrowPairRoot appRoot)
    check (name + ": refused") (pair = kptrNull)
    equal (name + ": leaks nothing") 0 cost

/// Run with one entry of the application's tables replaced.
let withEntry (table: KPtr) index value run =
    let old = kRd64 table (entry index)
    kWr64 table (entry index) value
    run ()
    kWr64 table (entry index) old

let leafAt root address =
    let slot = UmSection.umLeafSlot root address
    if slot = kptrNull then 0L else kRd64 slot 0<bytes>
let overlayVa = umUserWindowBase + int64 overlayIndex * 0x200000L * 1L<userva>
let loan = UmSection.umLoan

withPair "pair" (fun pair pdpt ->
    check "private top levels" (pair <> appRoot && pdpt <> appPdpt)
    equal "the target's frame" 0xAAAAL (marker pair)
    equal "the overlay" pairApp.Overlay (UmSection.umLeafSlot pair overlayVa)
    check "the application's ring" (leafAt pair linkVa <> 0L && leafAt pair linkVa = leafAt appRoot linkVa)
    // The executive's own directory also has the frame, but not the other two.
    check "the engine's ring is mapped in the target" (leafAt targetA peerVa <> 0L)
    equal "but not in the pair" kptrNull (UmSection.umLeafSlot pair peerVa)
    equal "the filtered directory, as a loan" (kRd64 appPdpt (entry 0) ||| loan) (kRd64 pdpt (entry 0)))
equal "the application still sees its frame" 0xAAAAL (marker appRoot)
equal "and its tables are unchanged" appBefore (appWords ())

// Supervisor entries are refreshed on the pair alone, from a stand-in kernel root.
let fakeRoot, fakePdpt = UmSection.umTryNewPage (), UmSection.umTryNewPage ()
kCopy fakeRoot kernelRoot 4096<bytes>
kWr64 fakeRoot (entry 1) (int64 (paddrOfKva fakePdpt) ||| 3L)
kWr64 fakeRoot (entry 2) (link fakePdpt)
kWr64 fakePdpt (entry 1) 0x40000083L
kWr64 fakePdpt (entry 4) 0x40000083L
withPair "refresh" (fun pair pdpt ->
    UserGate.umSyncSupervisorMappings fakeRoot pair
    equal "supervisor PML4 entry" (int64 (paddrOfKva fakePdpt) ||| 3L) (kRd64 pair (entry 2))
    equal "supervisor PDPT entry" 0x40000083L (kRd64 pdpt (entry 1))
    equal "no supervisor entry in the sparse window" 0L (kRd64 pdpt (entry 4))
    equal "the loan survives a refresh" 0xAAAAL (marker pair)
    equal "the application is not refreshed" appBefore (appWords ()))
equal "the kernel root is not written" kernelBefore (words kernelRoot)
pageFreeK fakePdpt
pageFreeK fakeRoot

// One temporary table stands for whatever an altered entry names.
let spareTable = UmSection.umTryNewPage ()
let lentTable = link spareTable ||| loan
let kernelLow = kRd64 kernelRoot (entry 0) &&& ~~~4L

for name, value in [ "writable", lentTable; "read-only", lentTable &&& ~~~2L; "accessed", lentTable ||| 0x20L ] do
    withEntry appRoot 0 value (fun () ->
        withPair ("KUSER " + name) (fun pair _ -> equal "KUSER entry" value (kRd64 pair (entry 0))))
withEntry appRoot 0 (int64 (paddrOfKva spareTable) ||| 3L) (fun () ->
    withPair "supervisor slot 0" (fun pair _ ->
        equal "the kernel's entry, not the source's" kernelLow (kRd64 pair (entry 0))))

withEntry appPdpt 4 lentTable (fun () ->
    withEntry appPdpt 11 (lentTable ||| 0x60L) (fun () ->
        withPair "sparse loans" (fun _ pdpt ->
            equal "both ends of the window" (lentTable, lentTable ||| 0x60L) (kRd64 pdpt (entry 4), kRd64 pdpt (entry 11))
            equal "absent slots stay absent" 0L (kRd64 pdpt (entry 5)))))

withEntry appPdpt 2 (link spareTable) (fun () ->
    withEntry appPdpt 12 lentTable (fun () ->
        withEntry appRoot 3 lentTable (fun () ->
            withPair "unrelated entries" (fun pair pdpt ->
                equal "are not borrowed" (0L, 0L, kernelBefore.[3] &&& ~~~4L)
                    (kRd64 pdpt (entry 2), kRd64 pdpt (entry 12), kRd64 pair (entry 3))))))

for index in [ 4; 11 ] do
    for name, value in
        [ "owned", link spareTable; "read-only", lentTable &&& ~~~2L; "supervisor", lentTable &&& ~~~4L
          "large", lentTable ||| 0x80L; "not present", lentTable &&& ~~~1L; "null", 7L ||| loan ] do
        withEntry appPdpt index value (fun () -> refuses (sprintf "sparse %d %s" index name))
for name, table, index in [ "PDPT", appRoot, 1; "directory", appPdpt, 0 ] do
    let good = kRd64 table (entry index)
    for fault, value in
        [ "lent", good ||| loan; "read-only", good &&& ~~~2L; "supervisor", good &&& ~~~4L
          "large", good ||| 0x80L; "absent", 0L; "null", 7L ] do
        withEntry table index value (fun () -> refuses (name + " " + fault))
for name, value in [ "owned", link spareTable; "large", lentTable ||| 0x80L; "null", 7L ||| loan ] do
    withEntry appRoot 0 value (fun () -> refuses ("KUSER " + name))
equal "a null root is refused" kptrNull (UserGate.umTryBorrowPairRoot kptrNull)
pageFreeK spareTable

for spare in 0 .. 1 do starved spare (fun () -> refuses (sprintf "%d free pages" spare)) |> ignore
starved 2 (fun () -> withPair "two free pages" (fun pair _ -> equal "is enough" 0xAAAAL (marker pair))) |> ignore

equal "every borrow left the application as it was" appBefore (appWords ())
destroy pairApp
let pairAccount = retireSupervisionOwner pairApp.Owner
equal "the worker's page and two for each borrow" (int64 (1 + 2 * borrows)) pairAccount.WorkerCharged
check "the borrows balance" (supervisionBalanced pairAccount)
equal "and no page is lost" pairBefore (pageFreeCount ())
targetsIntact "targets survive the borrows"

// ---- paired reload, then withdrawal while the AP's borrow is outstanding -----------

let leaseBefore = pageFreeCount ()
let leaseApp = build ()
let bsp, ap = leaseApp.First, leaseApp.Second
let bspState, apState = delegatedThreadState bsp, delegatedThreadState ap
check "both have registers of their own" (bspState <> kptrNull && apState <> kptrNull && bspState <> apState)
let pairMayRun () = delegatedPairRunnable leaseApp.Child bsp ap
check "the pair may run" (pairMayRun ())
equal "both are interrupted" (1L, 2L) (trapDelegatedInterrupt bsp 1L, trapDelegatedInterrupt ap 2L)
let ticketsOpen () = delegatedTrapOpen bsp 1L, delegatedTrapOpen ap 2L
check "a stopped pair may not run" (not (pairMayRun ()))

check "interrupts start enabled" VheapHost.interrupts
check "a stale second ticket is refused" (not (reloadDelegatedPair leaseApp.Child bsp 1L ap 1L))
check "and interrupts are enabled again" VheapHost.interrupts
equal "and both tickets stay open" (true, true) (ticketsOpen ())
check "and neither thread may run" (not (delegatedThreadRunnable bsp || delegatedThreadRunnable ap))

let callerEnabled = irqSaveDisable ()
let pairReloaded = reloadDelegatedPair leaseApp.Child bsp 1L ap 2L
let enabledInside = VheapHost.interrupts
irqRestore callerEnabled
check "the pair reloads under the caller's mask" pairReloaded
check "which the reload leaves in place" (callerEnabled && not enabledInside)
check "until the caller restores it" VheapHost.interrupts
equal "both tickets are consumed" (false, false) (ticketsOpen ())
check "the pair may run again" (pairMayRun ())

let loanCost, loanRoot = taking (fun () -> UserGate.umTryBorrowPairRoot (delegatedChildRoot leaseApp.Child))
check "the AP's root is borrowed" (loanRoot <> kptrNull)
equal "for two pages" 2 loanCost
accountSupervisionWorker leaseApp.Holder 2 0
let struct (apCell, apSlot, apSerial) = delegatedThreadLease ap
/// Asked on the AP, as its worker does.
let apDelegated () =
    VheapHost.cpu <- 1
    try asyncDelegationCurrent apCell apSlot apSerial finally VheapHost.cpu <- 0
check "the AP sees its delegation" (apDelegated ())

check "withdraw under the borrow" (withdrawChild leaseApp.Owner leaseApp.Serial)
equal "neither CPU may start again" (false, false) (pairMayRun (), apDelegated ())
equal "neither thread yields a ticket" (0L, 0L) (trapDelegatedInterrupt bsp 3L, trapDelegatedInterrupt ap 4L)
// Withdrawal does not unmap: the AP may still be inside its slice.
equal "the loan stays mapped until quiescence" 0xAAAAL (marker loanRoot)
let loanReleased, _ = taking (fun () -> UserGate.umReleasePairRoot loanRoot)
equal "release frees only the two pages" -2 loanReleased
accountSupervisionWorker leaseApp.Holder 0 2
destroy leaseApp
let leaseAccount = retireSupervisionOwner leaseApp.Owner
equal "the worker's page and the borrow" 3L leaseAccount.WorkerCharged
check "the withdrawn pair balances" (supervisionBalanced leaseAccount)
equal "and the allocator is level" leaseBefore (pageFreeCount ())
targetsIntact "targets survive the withdrawal"

let outstanding a =
    a.RootsCharged - a.RootsFreed, a.PagesCharged - a.PagesFreed, a.WorkerCharged - a.WorkerFreed

/// Build, end and retire one application. The allocator must agree with the account.
let scenario name expected ending =
    let before = pageFreeCount ()
    let app = build ()
    ending app
    let account = retireSupervisionOwner app.Owner
    equal (name + ": charged") (1L, appPages, 1L)
        (account.RootsCharged, account.PagesCharged, account.WorkerCharged)
    equal (name + ": outstanding") expected (outstanding account)
    equal (name + ": verdict") (expected = (0L, 0L, 0L)) (supervisionBalanced account)
    equal (name + ": allocator") before (pageFreeCount ())
    targetsIntact (name + ": targets survive")

scenario "normal exit" (0L, 0L, 0L) (fun app ->
    retireDelegatedThread app.First
    retireDelegatedThread app.Second
    destroy app)
scenario "cancel" (0L, 0L, 0L) (fun app ->
    equal "trap" 1L (trapDelegatedThread app.First 1L true)
    retireDelegatedThread app.First // discarded with its ticket unanswered
    destroy app
    retireDelegatedThread app.First
    revokeDelegatedChild app.Child)
scenario "withdrawn" (0L, 0L, 0L) (fun app ->
    equal "trap" 1L (trapDelegatedThread app.First 1L true)
    check "withdraw" (withdrawChild app.Owner app.Serial)
    check "not runnable" (not (delegatedThreadRunnable app.Second))
    destroy app)
scenario "revoked" (0L, 0L, 0L) (fun app ->
    revokeSupervision app.Owner
    check "dead" (not (delegatedChildLive app.Child))
    destroy app)

// The allocator refuses a page that is already free. Each refusal must show, although the
// pool itself ends up level.
let denies name expected (page: App -> KPtr) =
    scenario ("denied " + name) expected (fun app ->
        check "freed early" (pageTryFreeK (page app))
        check "refused twice" (not (pageTryFreeK (page app)))
        destroy app)
denies "thread" (0L, 1L, 0L) (fun app -> delegatedThreadState app.First)
denies "root" (1L, 1L, 0L) (fun app -> delegatedChildRoot app.Child)
denies "directory" (0L, 1L, 0L) (fun app -> tableOf (kRd64 (tableOf (kRd64 (delegatedChildRoot app.Child) 8<bytes>)) (entry 0)))
denies "link" (0L, 1L, 0L) (fun app -> kptrOf (int64 app.AppEnd))
denies "overlay" (0L, 1L, 0L) (fun app -> app.Overlay)
denies "worker" (0L, 0L, 1L) (fun app -> app.Worker)
denies "cell" (0L, 1L, 0L) (fun app -> let struct (cell, _, _) = delegatedThreadLease app.First in cell)

// A retired single thread is counted on its own path, not with the root.
scenario "denied retirement" (0L, 1L, 0L) (fun app ->
    pageFreeK (delegatedThreadState app.First)
    retireDelegatedThread app.First
    destroy app)

// An owner that retires before its holder has let go does not pass.
let early = build ()
let premature = retireSupervisionOwner early.Owner
equal "everything is outstanding" (1L, appPages, 1L) (outstanding premature)
check "and reported" (not (supervisionBalanced premature))
destroy early
let empty = retireSupervisionOwner early.Owner
check "an empty account is no proof" (not (supervisionBalanced empty))

UserGate.umFreeUserTable targetA 4
UserGate.umFreeUserTable targetB 4
equal "every page is free once" start (pageFreeCount ())

printfn "PASS=%d FAIL=0" checks
