// dotnet fsi --define:HOST_TEST scripts/test_nt_sparse.fsx
// Runs os/nt_sparse.fs against in-memory page tables and frame contents.
#load "../os/nt_sparse.fs"

open NtSparse
open NtSparse.HostPages

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let equal name expected actual =
    if expected <> actual then printfn "  %s: expected %A, got %A" name expected actual
    check name (expected = actual)

let rw, ro, na = 0, 1, 2
let sReserved, sRw, sRo, sNa = 0, 1, 2, 3
let ok, invalid, conflict, quota, uncommitted, denied = 0, 1, 2, 3, 4, 5
let windowPages = 0x200000

// ---- address-space fixtures -------------------------------------------------

let at index = index * 8<bytes>
let tableOf entry = kvaOfPaddr (paddrOf (entry &&& umPageAddressMask))
let link (k: KPtr) = int64 (paddrOfKva k) ||| 7L

let newRoot () =
    let root = umTryNewPage ()
    let pdpt = umTryNewPage ()
    kWr64 root (at 1) (link pdpt)
    root

let pdptOf root = tableOf (kRd64 root (at 1))

// Mirrors of ntOwnedPages and releaseUserPages in os/usermode.fs, which has
// no host build. They define what the surrounding code will count and free.
let rec ownedPages table level =
    let mutable total = 1
    for i = 0 to 511 do
        let entry = kRd64 table (at i)
        if entry &&& (umLoan ||| 5L) = 5L then
            total <- total + (if level > 1 then ownedPages (tableOf entry) (level - 1) else 1)
    total

let rec releasePages table level =
    let mutable freed = 0
    for i = 0 to 511 do
        let entry = kRd64 table (at i)
        if entry &&& (umLoan ||| 5L) = 5L then
            if level > 1 then freed <- freed + releasePages (tableOf entry) (level - 1)
            else
                pageFreeK (tableOf entry)
                freed <- freed + 1
    pageFreeK table
    freed + 1

let leafOf root page =
    let upper = kRd64 (pdptOf root) (at (4 + (page >>> 18)))
    if upper &&& 0x87L <> 7L then 0L
    else
        let lower = kRd64 (tableOf upper) (at ((page >>> 9) &&& 511))
        if lower &&& 0x87L <> 7L then 0L else kRd64 (tableOf lower) (at (page &&& 511))

let run space op start count protection =
    let opened = call space (0x20000000 ||| start)
    if opened <> 0 then opened
    else call space ((op <<< 24) ||| (protection <<< 21) ||| (count - 1))

let reserve space start count = run space 0x21 start count 0
let commit space start count protection = run space 0x22 start count protection
let decommit space start count = run space 0x23 start count 0
let release space start count = run space 0x24 start count 0
let protect space start count protection = run space 0x26 start count protection
let reserveCommit space start count protection = run space 0x28 start count protection
let fault space page = call space (0x25000000 ||| page)
let query space page = call space (0x27000000 ||| page)
let answer state run = 0x10000000 ||| (state <<< 21) ||| (run - 1)

// One user access to the first word of a page, with a demand fault if needed.
let touch root space page value =
    let write = Option.isSome value
    let need = umNx ||| 5L ||| (if write then 2L else 0L)
    if leafOf root page &&& 1L = 0L then fault space page |> ignore
    let leaf = leafOf root page
    if leaf &&& need <> need || leaf &&& umLoan <> 0L then None
    else
        let frame = tableOf leaf
        Option.iter (fun v -> kWr64 frame (at 0) v) value
        Some (kRd64 frame (at 0))

let store root space page value = touch root space page (Some value) = Some value
let load root space page = touch root space page None

let destroy name root space =
    let before = ownedPages root 4
    retire space
    equal (name + ": owned pages match released pages") before (releasePages root 4)

let baseline = frames.Count
let clean name = equal (name + ": no leaked frames") baseline frames.Count

let fresh maxPages =
    let root = newRoot ()
    let counter = budget maxPages
    root, counter, create root counter

// ---- tests -------------------------------------------------------------------

let testRange () =
    check "range" (contains 0x8100000000L && contains 0x82FFFFFFFFL)
    check "outside range" (not (contains 0x80FFFFFFFFL) && not (contains 0x8300000000L) && not (contains -1L))

let testProtocol () =
    let root, counter, space = fresh 100
    equal "second word alone" invalid (call space 0x21000000)
    equal "negative word" invalid (call space -1)
    equal "start above the window field" invalid (call space 0x20200000)
    equal "unknown op" invalid (call space 0x29000000)
    equal "fault with stray bits" invalid (call space 0x25200000)
    equal "query with stray bits" invalid (call space 0x27200000)
    equal "protection 3" invalid (run space 0x28 0 1 3)
    equal "bit 23" invalid (run space 0x28 0 1 4)
    equal "invalid word closed the transaction" invalid (call space 0x21000000)
    call space 0x20000000 |> ignore
    equal "a second start is invalid" invalid (call space 0x20000001)
    equal "and cancels the first" invalid (call space 0x21000000)
    call space 0x20000000 |> ignore
    equal "a query is not a second word" invalid (query space 0)
    equal "and cancels" invalid (call space 0x21000000)
    call space 0x20000000 |> ignore
    cancel space
    equal "explicit cancel" invalid (call space 0x21000000)
    equal "overflow at the end" invalid (reserve space (windowPages - 1) 2)
    equal "overflow from the middle" invalid (reserve space 1 windowPages)
    equal "nothing was reserved" conflict (query space 0)
    equal "commit a page for the fault test" ok (reserveCommit space 0 1 rw)
    call space 0x20000010 |> ignore
    equal "a fault is served inside a transaction" ok (fault space 0)
    equal "and leaves it open" ok (call space 0x21000000)
    equal "at its own start page" (answer sReserved 1) (query space 0x10)
    call space 0x20000020 |> ignore
    equal "a refused fault is still a valid one" uncommitted (fault space 0x10)
    equal "so is a fault outside every VAD" conflict (fault space 0x30)
    equal "the transaction survives both" ok (call space 0x28000001)
    equal "with its own length and protection" (answer sRw 2) (query space 0x20)
    equal "a completed transaction is closed" invalid (call space 0x21000000)
    call space 0x20000030 |> ignore
    equal "a malformed fault is not served" invalid (call space 0x25200000)
    equal "and cancels" invalid (call space 0x21000000)
    equal "a fault opens nothing" ok (fault space 0)
    equal "so a second word is still alone" invalid (call space 0x21000000)
    equal "charge" 3 (charged counter)
    destroy "protocol" root space
    clean "protocol"

let testLargeReserve () =
    let root, counter, space = fresh windowPages
    let live = frames.Count
    equal "reserve all 8 GiB" ok (reserve space 0 windowPages)
    equal "reserved query" (answer sReserved windowPages) (query space 0)
    equal "last reserved page" (answer sReserved 1) (query space (windowPages - 1))
    equal "reserve charges nothing" 0 (charged counter)
    equal "commit all 8 GiB" ok (commit space 0 windowPages rw)
    equal "commit charge" windowPages (charged counter)
    equal "no frames for reserve or commit" live frames.Count
    equal "fault first page" ok (fault space 0)
    equal "fault last page" ok (fault space (windowPages - 1))
    equal "two frames, each with two tables" (live + 6) frames.Count
    check "last page is NX writable" (leafOf root (windowPages - 1) &&& (umNx ||| umLoan ||| 7L) = (umNx ||| 7L))
    equal "last page starts zero" (Some 0L) (load root space (windowPages - 1))
    check "last page holds data" (store root space (windowPages - 1) 77L && load root space (windowPages - 1) = Some 77L)
    equal "release all" ok (release space 0 windowPages)
    equal "release refunds" 0 (charged counter)
    equal "only page directories remain" (live + 2) frames.Count
    equal "released query" conflict (query space 0)
    destroy "large" root space
    clean "large"

let testCollision () =
    let root, _, space = fresh 1000
    equal "first VAD" ok (reserve space 100 50)
    equal "same range" conflict (reserve space 100 50)
    equal "overlap left" conflict (reserve space 90 11)
    equal "overlap right" conflict (reserveCommit space 149 10 rw)
    equal "enclosing" conflict (reserve space 0 1000)
    equal "adjacent right" ok (reserve space 150 10)
    equal "adjacent left" ok (reserve space 90 10)
    equal "runs do not cross VADs" (answer sReserved 50) (query space 100)
    equal "commit across VADs" conflict (commit space 140 20 rw)
    equal "protect across VADs" conflict (protect space 140 20 ro)
    equal "decommit across VADs" conflict (decommit space 140 20)
    equal "commit of free pages" conflict (commit space 500 1 rw)
    equal "partial release" conflict (release space 100 49)
    equal "release past the end" conflict (release space 100 60)
    equal "release off base" conflict (release space 101 49)
    equal "release free pages" conflict (release space 500 1)
    equal "exact release" ok (release space 100 50)
    equal "neighbors survive" (answer sReserved 10) (query space 150)
    equal "range can be reused" ok (reserve space 100 50)
    destroy "collision" root space
    clean "collision"

let testStates () =
    let root, counter, space = fresh 100
    equal "reserve" ok (reserve space 510 20)
    equal "fault on reserved" uncommitted (fault space 510)
    equal "fault on free" conflict (fault space 509)
    equal "protect reserved" uncommitted (protect space 510 2 ro)
    equal "commit inside" ok (commit space 511 4 rw)
    equal "protect a mixed range" uncommitted (protect space 510 3 ro)
    equal "homogeneous run" (answer sRw 4) (query space 511)
    check "write both sides of a table boundary" (store root space 511 11L && store root space 512 12L)
    equal "read-only" ok (protect space 511 2 ro)
    equal "read-only keeps contents" (Some 11L) (load root space 511)
    check "read-only refuses writes" (not (store root space 511 1L))
    equal "recommit a mixed range as read-only" ok (commit space 510 20 ro)
    equal "charge counts each page once" 20 (charged counter)
    equal "every page has the new protection" (answer sRo 20) (query space 510)
    check "recommit keeps contents" (load root space 511 = Some 11L && load root space 512 = Some 12L)
    check "present pages lost write access" (not (store root space 511 1L) && not (store root space 512 1L))
    equal "recommit as writable" ok (commit space 510 20 rw)
    equal "one writable run" (answer sRw 20) (query space 510)
    check "present pages are writable again" (store root space 511 11L && store root space 512 12L)
    equal "recommit as no access" ok (commit space 511 2 na)
    equal "present pages are hidden" denied (fault space 511)
    equal "recommit reveals them" ok (commit space 511 2 rw)
    check "with their contents" (load root space 511 = Some 11L && load root space 512 = Some 12L)
    equal "recommits are not charged" 20 (charged counter)
    let live = frames.Count
    let shown = ownedPages root 4
    equal "no access" ok (protect space 511 3 na)
    equal "no-access query" (answer sNa 3) (query space 511)
    equal "no-access fault" denied (fault space 511)
    check "no-access leaf is not present" (leafOf root 511 &&& 1L = 0L && leafOf root 511 <> 0L)
    equal "hidden frames stay allocated" live frames.Count
    equal "hidden frames are not walker-owned" (shown - 2) (ownedPages root 4)
    equal "no access keeps its charge" 20 (charged counter)
    equal "restore" ok (protect space 511 3 rw)
    check "contents survive no access" (load root space 511 = Some 11L && load root space 512 = Some 12L)
    equal "runs rejoin" (answer sRw 20) (query space 510)
    equal "fault is idempotent" ok (fault space 511)
    equal "protection on absent pages applies at the fault" ok (protect space 520 1 ro)
    check "absent read-only page" (load root space 520 = Some 0L && not (store root space 520 1L))
    equal "hide before release" ok (protect space 512 1 na)
    equal "release visible and hidden frames" ok (release space 510 20)
    equal "release refunds" 0 (charged counter)
    destroy "states" root space
    clean "states"

let testDecommit () =
    let root, counter, space = fresh 100
    equal "reserve and commit" ok (reserveCommit space 0 10 rw)
    check "store" (store root space 4 44L && store root space 5 55L)
    let live = frames.Count
    equal "decommit one" ok (decommit space 4 1)
    equal "frame returned" (live - 1) frames.Count
    equal "charge returned" 9 (charged counter)
    equal "split run" (answer sRw 4) (query space 0)
    equal "decommitted query" (answer sReserved 1) (query space 4)
    equal "decommitted fault" uncommitted (fault space 4)
    equal "neighbor intact" (Some 55L) (load root space 5)
    equal "repeat decommit" ok (decommit space 4 1)
    equal "no double refund" 9 (charged counter)
    equal "recommit" ok (commit space 4 1 rw)
    equal "recommitted page is zero" (Some 0L) (load root space 4)
    equal "coalesced again" (answer sRw 10) (query space 0)
    equal "hide" ok (protect space 5 1 na)
    equal "decommit all" ok (decommit space 0 10)
    equal "all refunded" 0 (charged counter)
    equal "VAD remains" (answer sReserved 10) (query space 0)
    destroy "decommit" root space
    clean "decommit"

let testQuota () =
    let counter = budget 10
    let rootA, rootB = newRoot (), newRoot ()
    let a, b = create rootA counter, create rootB counter
    equal "A commits" ok (reserveCommit a 0 6 rw)
    equal "B exceeds the shared budget" quota (reserveCommit b 0 5 rw)
    equal "failed reserve left nothing" conflict (query b 0)
    equal "B fits" ok (reserveCommit b 0 4 rw)
    equal "same address in both roots" 10 (charged counter)
    equal "B reserves" ok (reserve b 10 5)
    equal "commit over budget" quota (commit b 10 1 rw)
    equal "failed commit left state" (answer sReserved 5) (query b 10)
    equal "failed commit left charge" 10 (charged counter)
    equal "recommit needs no budget" ok (commit a 0 6 ro)
    equal "and applies its protection" (answer sRo 6) (query a 0)
    equal "recommit back" ok (commit a 0 6 rw)
    equal "recommits left charge" 10 (charged counter)
    check "independent contents" (store rootA a 0 1L && store rootB b 0 2L && load rootA a 0 = Some 1L)
    equal "A's extra page is not B's" conflict (query b 5)
    destroy "quota A" rootA a
    equal "retirement refunds A" 4 (charged counter)
    equal "B survives" (Some 2L) (load rootB b 0)
    equal "B uses the refund" ok (commit b 10 5 na)
    destroy "quota B" rootB b
    equal "all refunded" 0 (charged counter)
    equal "retired space rejects calls" invalid (query b 0)
    retire b
    equal "second retire is harmless" 0 (charged counter)
    clean "quota"

let testOutOfMemory () =
    let root, counter, space = fresh 10
    equal "commit" ok (reserveCommit space 0 2 rw)
    let live = frames.Count
    for available = 0 to 2 do
        allocationsLeft <- available
        equal (sprintf "fault with %d frames" available) quota (fault space 0)
        equal "failed fault frees its frames" live frames.Count
    allocationsLeft <- 3
    equal "fault with exactly enough" ok (fault space 0)
    equal "shared table, no frame" quota (fault space 1)
    allocationsLeft <- System.Int32.MaxValue
    equal "retry" ok (fault space 1)
    equal "faults do not change the charge" 2 (charged counter)
    destroy "memory" root space
    clean "memory"

let testRetireHidden () =
    let root, counter, space = fresh 20
    equal "commit" ok (reserveCommit space 1000 10 rw)
    for page = 1000 to 1009 do check "populate" (store root space page (int64 page))
    equal "hide half" ok (protect space 1000 5 na)
    destroy "hidden" root space
    equal "refund" 0 (charged counter)
    clean "hidden"

let testMetadata () =
    let root, counter, space = fresh 10000
    let mutable made = 0
    while made < 5000 && reserve space (2 * made) 1 = ok do made <- made + 1
    equal "bounded reservations" 2048 made
    equal "excess is a quota error" quota (reserve space (2 * made) 1)
    equal "last one is intact" (answer sReserved 1) (query space (2 * made - 2))
    for i = 0 to made - 1 do
        if release space (2 * i) 1 <> ok then check "release" false
    equal "one VAD" ok (reserveCommit space 0 5000 rw)
    check "store" (store root space 4500 9L)
    let mutable page = 1
    while page < 5000 && protect space page 1 ro = ok do page <- page + 2
    check "bounded protection runs" (page < 5000)
    equal "decommit needing a run fails" quota (decommit space 4500 1)
    equal "and preserves the page" (Some 9L) (load root space 4500)
    equal "and its charge" 5000 (charged counter)
    equal "whole release needs no run" ok (release space 0 5000)
    destroy "metadata" root space
    clean "metadata"

let testAlias () =
    let root, _, space = fresh 1000
    let app = newRoot ()
    let source, target = pdptOf root, pdptOf app
    let supervisor = 0x123000L ||| 3L
    kWr64 target (at 5) supervisor
    equal "commit" ok (reserveCommit space 0 1 rw)
    equal "commit under the app's supervisor entry" ok (reserveCommit space (1 <<< 18) 1 rw)
    check "store" (store root space 0 5L && store root space (1 <<< 18) 6L)
    alias root app true
    equal "borrowed directory" (kRd64 source (at 4) ||| umLoan) (kRd64 target (at 4))
    equal "supervisor entry kept" supervisor (kRd64 target (at 5))
    equal "absent entry" 0L (kRd64 target (at 6))
    check "same frame" (tableOf (leafOf app 0) = tableOf (leafOf root 0))
    equal "app owns only its two tables" 2 (ownedPages app 4)
    alias root app false
    equal "withdrawn" 0L (kRd64 target (at 4))
    equal "supervisor entry still kept" supervisor (kRd64 target (at 5))
    kWr64 source (at 6) supervisor
    alias root app true
    equal "child supervisor entry is not exposed" 0L (kRd64 target (at 6))
    equal "reserve over a child supervisor entry" conflict (reserve space ((3 <<< 18) - 1) 1)
    kWr64 source (at 6) 0L
    // The real window never closes again; here that shows each gate alone.
    equal "commit in the active window" ok (reserveCommit space (3 <<< 18) 1 rw)
    let borrowed = kRd64 target (at 4)
    sparseEnabled <- false
    equal "reserve in an inactive window" conflict (reserve space ((3 <<< 18) + 1) 1)
    equal "reserve and commit in an inactive window" conflict (reserveCommit space ((3 <<< 18) + 1) 1 rw)
    equal "fault in an inactive window" conflict (fault space (3 <<< 18))
    equal "child entry untouched" 0L (kRd64 source (at 7))
    alias root app false
    equal "an inactive window is not aliased" borrowed (kRd64 target (at 4))
    sparseEnabled <- true
    equal "fault in the active window" ok (fault space (3 <<< 18))
    alias root app false
    kWr64 target (at 5) 0L
    releasePages app 4 |> ignore
    destroy "alias" root space
    clean "alias"

// Compare every result, page state, charge and stored word with a flat model.
let testModel () =
    let size, origin = 96, (1 <<< 18) - 48
    let random = System.Random 7
    let root, counter, space = fresh 60
    let owner = Array.create size (-1)
    let state = Array.zeroCreate<int> size
    let words = Array.zeroCreate<int64> size
    let used () = Seq.sumBy (fun i -> if owner.[i] >= 0 && state.[i] <> 0 then 1 else 0) (seq { 0 .. size - 1 })
    let mutable good = true
    let mutable step = 0
    while good && step < 6000 do
        let first = random.Next size
        let count = 1 + random.Next (min 24 (size - first))
        let last = first + count - 1
        let protection = random.Next 3
        let one = owner.[first] >= 0 && Seq.forall (fun i -> owner.[i] = owner.[first]) (seq { first .. last })
        let add = Seq.sumBy (fun i -> if state.[i] = 0 then 1 else 0) (seq { first .. last })
        let kind = random.Next 8
        let start = origin + first
        let expected, actual =
            match kind with
            | 0 | 1 ->
                let expected =
                    if Seq.exists (fun i -> owner.[i] >= 0) (seq { first .. last }) then conflict
                    elif kind = 1 && used () + count > 60 then quota
                    else ok
                if expected = ok then
                    for i = first to last do
                        owner.[i] <- first
                        state.[i] <- if kind = 1 then protection + 1 else 0
                        words.[i] <- 0L
                expected, (if kind = 0 then reserve space start count else reserveCommit space start count protection)
            | 2 ->
                let expected = if not one then conflict elif used () + add > 60 then quota else ok
                if expected = ok then
                    for i = first to last do
                        if state.[i] = 0 then words.[i] <- 0L
                        state.[i] <- protection + 1
                expected, commit space start count protection
            | 3 ->
                if one then for i = first to last do state.[i] <- 0
                (if one then ok else conflict), decommit space start count
            | 4 ->
                let expected = if not one then conflict elif add > 0 then uncommitted else ok
                if expected = ok then for i = first to last do state.[i] <- protection + 1
                expected, protect space start count protection
            | 5 ->
                let whole = one && owner.[first] = first && (last = size - 1 || owner.[last + 1] <> first)
                if whole then
                    for i = first to last do
                        owner.[i] <- -1
                        state.[i] <- 0
                (if whole then ok else conflict), release space start count
            | _ ->
                let allowed = owner.[first] >= 0 && state.[first] = sRw
                let value = int64 (step + 1)
                if allowed then words.[first] <- value
                (if allowed then 1 else 0), (if store root space start value then 1 else 0)
        good <- expected = actual && charged counter = used ()
        for i = 0 to size - 1 do
            let page = origin + i
            let expected =
                if owner.[i] < 0 then conflict
                else
                    let mutable finish = i
                    while finish < size && owner.[finish] = owner.[i] && state.[finish] = state.[i] do finish <- finish + 1
                    answer state.[i] (finish - i)
            if query space page <> expected then good <- false
            // Check frames that exist, visible or hidden, without faulting more in.
            let leaf = leafOf root page
            if leaf <> 0L then
                if owner.[i] < 0 || state.[i] = 0 || kRd64 (tableOf leaf) (at 0) <> words.[i] then good <- false
                // Present, writable and user bits must follow the model's protection.
                if leaf &&& 7L <> [| 0L; 7L; 5L; 0L |].[state.[i]] then good <- false
        if not good then printfn "  model diverged at step %d: op %d first %d count %d" step kind first count
        step <- step + 1
    check "random operations match the model" good
    destroy "model" root space
    equal "model refund" 0 (charged counter)
    clean "model"

testRange ()
testProtocol ()
testLargeReserve ()
testCollision ()
testStates ()
testDecommit ()
testQuota ()
testOutOfMemory ()
testRetireHidden ()
testMetadata ()
testAlias ()
testModel ()

printfn "nt_sparse: %d passed, %d failed" passed failed
if failed > 0 then exit 1
