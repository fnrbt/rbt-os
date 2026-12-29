// bash scripts/test_env_memory.sh
// Delegated guest memory (os/env_memory.fs) over the real Launch and UserProcess modules.
// The shell script copies this file next to the sources it loads.
//
// Scope and grant IDs are local to one Space. Nothing here assumes their values, or that
// scopes and grants, or two Spaces, draw from distinct numbers.
#load "Wire.fs" "Environment.protocol.g.fs" "Launch.fs" "user_process.fs" "env_memory.fs"

module U = UserProcess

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

let expectOk name res =
    match res with
    | Ok v ->
        passed <- passed + 1
        v
    | Error (e: U.UserProcessError) -> failwithf "FAIL: %s (unexpected Error %A)" name e

let need name (value: 'a option) =
    match value with
    | Some v -> v
    | None -> failwithf "FAIL: %s (got None)" name

let page = 4096L
let windowVa = U.userWindowBase + 0x08000000L
let windowPages = 4096L
let codeVa = U.userWindowBase + 0x10000L
let foreignVa = U.userWindowBase + 0x02000000L // where EnvProcess maps its start grant
let codeBytes = [| 0x90uy; 0xC3uy |]

let va index = windowVa + index * page
let indexOf address = (address - windowVa) / page

/// Would become 0 if a 64-bit argument were cut to 32 bits.
let high = 1L <<< 32
/// Becomes 0 when multiplied by the page size.
let wrap = 1L <<< 52

// ---- fixture ----------------------------------------------------------------

type Fixture =
    { Root: Launch.Root
      Release: unit -> unit
      RootPages: int      // available in Root before anything was reserved
      Domain: U.Domain
      Process: U.UserProc
      Foreign: U.SharedRegion
      Used: int           // charged to Domain before attach
      Free: int64         // left in Domain before attach
      Space: EnvMemory.Space }

let domainPages = 32

/// A process with code, a stack and one read-only mapping that EnvMemory does not own.
let start () : Fixture =
    let limit : Launch.Budget = { Pages = domainPages + 64; Threads = 4; Children = 8 }
    let root = need "launch root" (Launch.root limit [||])
    let rootPages = (Launch.available root).Pages
    let release = need "reserve the domain" (Launch.reservePages root domainPages)
    equal "reservation is charged" (rootPages - domainPages) (Launch.available root).Pages
    let domain = U.createRoot domainPages 1
    let code : U.SegmentSpec =
        { UserVa = codeVa; Pages = 1; Kind = U.CodeRx; InitialBytes = Some codeBytes }
    let sb = expectOk "spawn" (U.spawn domain [| code |] codeVa U.defaultStackVa)
    let foreign = expectOk "foreign region" (U.createSharedRegion domain 1)
    expectOk "foreign mapping" (U.mapSharedRegion sb foreign foreignVa 0 1 U.ReadOnly) |> ignore
    U.releaseSharedRegion foreign
    let used = domain.UsedPages
    { Root = root; Release = release; RootPages = rootPages
      Domain = domain; Process = sb; Foreign = foreign
      Used = used; Free = int64 (domain.MemBudgetPages - used)
      Space = EnvMemory.attach root sb }

let call (f: Fixture) op a b c d : int64 = EnvMemory.call f.Space op a b c d
let remaining f scope = call f 0L scope 0L 0L 0L
let derive f parent pages = call f 1L parent pages 0L 0L
let grant f scope pages = call f 2L scope pages 0L 0L
let map f id index offset count = call f 3L id index offset count
let unmap f index = call f 4L index 0L 0L 0L
let drop f id = call f 5L id 0L 0L 0L
let withdraw f id = call f 6L id 0L 0L 0L
let revoke f scope = call f 7L scope 0L 0L 0L

let denied name result = equal (name + " denied") -1L result
let done' name result = equal name 0L result

let issued name id =
    if id <= 0L then failwithf "FAIL: %s (expected a positive ID, got %d)" name id
    passed <- passed + 1
    id

let mapped name f id index offset count =
    let address = map f id index offset count
    if address <> va index then failwithf "FAIL: %s (expected VA %d, got %d)" name (va index) address
    passed <- passed + 1

let perm (f: Fixture) address = U.queryPagePerm f.Process address
let unmapped name f index = equal (name + " unmapped") None (perm f (va index))

/// The backing object of the mapping that starts at this window page.
let backing name (f: Fixture) index : U.SharedRegion =
    let region = need name (Seq.tryFind (fun (r: U.Region) -> r.UserVa = va index) f.Process.Regions)
    need (name + " backing") region.Shared

/// References left, and pages handed back to the allocator so far.
let refs name (sr: U.SharedRegion) count =
    let freed = if count = 0 then sr.Pages else 0
    equal name (count, freed, (count = 0)) (sr.RefCount, sr.FreeCount, sr.Freed)

let read name (f: Fixture) address length : byte[] =
    let bytes = Array.create length 0xEEuy
    expectOk name (U.readGuest f.Process address bytes 0 length)
    bytes

let write name (f: Fixture) address (bytes: byte[]) =
    expectOk name (U.writeGuest f.Process address bytes 0 bytes.Length)

let zeroed name f index pages =
    check (name + " zeroed") (Array.forall ((=) 0uy) (read name f (va index) (pages * int page)))

/// Everything the guest had before attach.
let untouched name (f: Fixture) =
    check (name + ": process alive") f.Process.Alive
    equal (name + ": code permission") (Some U.ExecRead) (perm f codeVa)
    equal (name + ": code bytes") codeBytes (read name f codeVa codeBytes.Length)
    equal (name + ": stack permission") (Some U.ReadWrite) (perm f U.defaultStackVa)
    equal (name + ": foreign permission") (Some U.ReadOnly) (perm f foreignVa)
    refs (name + ": foreign backing") f.Foreign 1

/// Close twice, then kill and give the reservation back. Every page returns once.
let finish name (f: Fixture) =
    for round in [ "close"; "second close" ] do
        let name = name + " " + round
        EnvMemory.close f.Space
        untouched name f
        equal (name + ": domain charge") f.Used f.Domain.UsedPages
        equal (name + ": scopes") 0 f.Domain.Children.Count
        equal (name + ": regions") 0 f.Domain.SharedRegions.Count
        let inWindow (r: U.Region) = r.UserVa >= windowVa && r.UserVa < va windowPages
        check (name + ": window empty") (not (Seq.exists inWindow f.Process.Regions))
    denied (name + ": closed remaining") (remaining f 0L)
    denied (name + ": closed derive") (derive f 0L 1L)
    denied (name + ": closed grant") (grant f 0L 1L)
    U.kill f.Process
    refs (name + ": foreign freed by kill") f.Foreign 0
    equal (name + ": domain empty") (0, 0) (f.Domain.UsedPages, f.Domain.UsedProcesses)
    U.revokeDomain f.Domain
    f.Release ()
    equal (name + ": reservation returned") f.RootPages (Launch.available f.Root).Pages

// ---- tests ------------------------------------------------------------------

let testBudgets () =
    let f = start ()
    equal "root scope" f.Free (remaining f 0L)
    let launchPages = (Launch.available f.Root).Pages

    let a = issued "scope a" (derive f 0L 8L)
    equal "a is empty" 8L (remaining f a)
    equal "a is carved from the root" (f.Free - 8L) (remaining f 0L)
    let b = issued "scope b" (derive f a 3L)
    check "scope IDs differ" (a <> b)
    equal "b is empty" 3L (remaining f b)
    equal "b is carved from a" 5L (remaining f a)
    equal "b costs the root nothing more" (f.Free - 8L) (remaining f 0L)

    denied "grant above b" (grant f b 4L)
    denied "scope above b" (derive f b 4L)
    let g = issued "fill b" (grant f b 3L)
    equal "b is full" 0L (remaining f b)
    denied "grant in a full scope" (grant f b 1L)
    denied "scope in a full scope" (derive f b 1L)
    equal "a is not charged for b's grant" 5L (remaining f a)
    let h = issued "fill a" (grant f a 5L)
    check "grant IDs differ" (g <> h)
    equal "a is full" 0L (remaining f a)

    // The pages belong to the domain, which was reserved before attach.
    equal "launch root is not charged again" launchPages (Launch.available f.Root).Pages

    let rest = issued "rest of the root" (grant f 0L (f.Free - 8L))
    equal "root is full" 0L (remaining f 0L)
    denied "grant in a full root" (grant f 0L 1L)
    denied "scope in a full root" (derive f 0L 1L)
    equal "domain is fully charged" domainPages f.Domain.UsedPages
    done' "drop an unmapped grant" (drop f rest)
    equal "its pages return" (f.Free - 8L) (remaining f 0L)
    denied "map after the last reference" (map f rest 0L 0L 1L)
    denied "withdraw after the last reference" (withdraw f rest)

    for name, pages in
        [ "zero", 0L; "negative", -1L; "minimum", System.Int64.MinValue
          "maximum", System.Int64.MaxValue; "truncating", high + 1L ] do
        denied (name + " grant") (grant f 0L pages)
        if pages <> 0L then denied (name + " scope") (derive f 0L pages)
    for name, scope in
        [ "negative", -1L; "minimum", System.Int64.MinValue; "maximum", System.Int64.MaxValue
          "truncating root", high; "truncating a", high + a ] do
        denied (name + " scope: remaining") (remaining f scope)
        denied (name + " scope: derive") (derive f scope 1L)
        denied (name + " scope: grant") (grant f scope 1L)
        denied (name + " scope: revoke") (revoke f scope)
    denied "unknown operation" (call f 8L 0L 0L 0L 0L)
    denied "negative operation" (call f -1L 0L 0L 0L 0L)
    denied "truncating operation" (call f high 0L 0L 0L 0L)
    equal "refusals cost nothing" (f.Free - 8L, 0L, 0L) (remaining f 0L, remaining f a, remaining f b)
    finish "budgets" f

let testMapping () =
    let f = start ()
    let g = issued "grant" (grant f 0L 2L)
    mapped "writable" f g 0L 0L 2L
    let sr = backing "writable" f 0L
    refs "creator and one mapping" sr 2
    zeroed "new grant" f 0L 2
    // Straddles both pages, so an alias of page 1 sees only the second half.
    write "write" f (va 1L - 4L) [| 1uy .. 8uy |]

    mapped "read-only" f g 10L 1L -1L
    refs "creator and two mappings" sr 3
    equal "alias sees the write" [| 5uy .. 8uy |] (read "alias" f (va 10L) 4)
    write "write again" f (va 1L) [| 42uy |]
    equal "alias sees later writes" [| 42uy; 6uy |] (read "alias" f (va 10L) 2)

    equal "writable is not executable" [ Some U.ReadWrite; Some U.ReadWrite ] [ perm f (va 0L); perm f (va 1L) ]
    equal "alias is read-only" (Some U.ReadOnly) (perm f (va 10L))
    unmapped "alias covers one page, the next" f 11L
    equal "write through the alias" (Error U.Denied) (U.writeGuest f.Process (va 10L) [| 1uy |] 0 1)
    equal "write to code" (Error U.Denied) (U.writeGuest f.Process codeVa [| 1uy |] 0 1)

    // Occupied destinations, whole and partial, do not replace what is there.
    denied "same destination" (map f g 0L 0L 2L)
    denied "overlap at the end" (map f g 1L 0L -1L)
    denied "overlap from below" (map f g 9L 0L 2L)
    refs "overlaps take no reference" sr 3
    equal "overlap left the permission" (Some U.ReadOnly) (perm f (va 10L))

    // The last page of the window is usable, the one after it is not.
    mapped "last page" f g (windowPages - 1L) 0L -1L
    done' "unmap the last page" (unmap f (windowPages - 1L))
    mapped "last two pages" f g (windowPages - 2L) 0L -2L
    done' "unmap the last two pages" (unmap f (windowPages - 2L))

    denied "unmap inside a mapping" (unmap f 1L)
    equal "still mapped" (Some U.ReadWrite) (perm f (va 1L))
    done' "unmap" (unmap f 0L)
    unmapped "first page" f 0L
    unmapped "second page" f 1L
    denied "unmap twice" (unmap f 0L)
    refs "unmap returns one reference" sr 2
    equal "mappings are not charged" (f.Free - 2L) (remaining f 0L)
    mapped "destination is free again" f g 0L 1L 1L
    equal "contents survive a remap" [| 42uy |] (read "remap" f (va 0L) 1)
    finish "mapping" f
    refs "mapping: backing" sr 0

let testRefusedAddresses () =
    let f = start ()
    let g = issued "grant" (grant f 0L 2L)
    mapped "mapping" f g 100L 0L 1L
    let sr = backing "mapping" f 100L
    let minimum, maximum = System.Int64.MinValue, System.Int64.MaxValue

    for name, id in
        [ "zero", 0L; "negative", -1L; "minimum", minimum; "maximum", maximum; "truncating", high + g ] do
        denied (name + " grant: map") (map f id 200L 0L 1L)
        denied (name + " grant: drop") (drop f id)
        denied (name + " grant: withdraw") (withdraw f id)

    for name, offset, count in
        [ "zero count", 0L, 0L
          "count above the grant", 0L, 3L
          "read-only count above the grant", 0L, -3L
          "minimum count", 0L, minimum
          "maximum count", 0L, maximum
          "truncating count", 0L, high + 1L
          "truncating read-only count", 0L, -high - 1L
          "negative offset", -1L, 1L
          "offset at the end", 2L, 1L
          "range past the end", 1L, 2L
          "read-only range past the end", 1L, -2L
          "minimum offset", minimum, 1L
          "maximum offset", maximum, 1L
          "truncating offset", high, 1L ] do
        denied name (map f g 200L offset count)

    let outside =
        [ "below the window", -1L
          "above the window", windowPages
          "code", indexOf codeVa
          "stack", indexOf U.defaultStackVa
          "foreign mapping", indexOf foreignVa
          "minimum", minimum
          "maximum", maximum
          "truncating", high + 100L
          "wrapping", wrap + 100L ]
    for name, index in outside do
        denied (name + " destination: unmap") (unmap f index)
        denied (name + " destination: map") (map f g index 0L 1L)
    // Page 100 is occupied, which would hide a bad conversion. Page 101 is free.
    denied "truncating free destination" (map f g (high + 101L) 0L 1L)
    denied "wrapping free destination" (map f g (wrap + 101L) 0L 1L)
    denied "range past the window" (map f g (windowPages - 1L) 0L 2L)
    denied "read-only range past the window" (map f g (windowPages - 1L) 0L -2L)
    denied "unmap a free page" (unmap f 101L)

    unmapped "refused destination" f 200L
    unmapped "refused aliases" f 101L
    unmapped "refused last page" f (windowPages - 1L)
    refs "refusals take no reference" sr 2
    equal "refusals cost nothing" (f.Free - 2L) (remaining f 0L)
    equal "mapping kept" (Some U.ReadWrite) (perm f (va 100L))
    untouched "refusals" f
    finish "addresses" f
    refs "addresses: backing" sr 0

let testDrop () =
    let f = start ()
    let g = issued "grant" (grant f 0L 3L)
    mapped "writable" f g 0L 0L 3L
    mapped "read-only" f g 8L 0L -3L
    let sr = backing "writable" f 0L
    refs "creator and two mappings" sr 3
    done' "drop" (drop f g)
    refs "mappings pin the backing" sr 2
    equal "pinned pages stay charged" (f.Free - 3L) (remaining f 0L)
    denied "map a dropped grant" (map f g 20L 0L 1L)
    unmapped "dropped grant" f 20L
    // Whatever a repeated drop reports, it must not take a mapping's reference.
    drop f g |> ignore
    refs "second drop" sr 2
    write "write after drop" f (va 2L) [| 7uy |]
    equal "alias after drop" [| 7uy |] (read "alias after drop" f (va 10L) 1)

    done' "unmap one" (unmap f 0L)
    refs "one mapping left" sr 1
    equal "still charged" (f.Free - 3L) (remaining f 0L)
    equal "last alias still reads" [| 7uy |] (read "last alias" f (va 10L) 1)
    done' "unmap the last" (unmap f 8L)
    refs "freed by the last unmap" sr 0
    equal "refunded" f.Free (remaining f 0L)
    denied "unmap after free" (unmap f 8L)
    denied "drop after free" (drop f g)
    denied "withdraw after free" (withdraw f g)
    refs "freed once" sr 0
    equal "refunded once" f.Free (remaining f 0L)

    let next = issued "regrant" (grant f 0L 3L)
    check "grant ID is fresh" (next <> g)
    mapped "regrant" f next 0L 0L 3L
    zeroed "regrant" f 0L 3
    denied "old ID after regrant" (map f g 20L 0L 1L)
    finish "drop" f
    refs "drop: freed once" sr 0

let testWithdraw () =
    let f = start ()
    let kept = issued "kept" (grant f 0L 1L)
    mapped "kept" f kept 50L 0L 1L
    write "kept" f (va 50L) [| 9uy |]
    let keptBacking = backing "kept" f 50L

    for dropFirst in [ false; true ] do
        let name = if dropFirst then "withdraw after drop" else "withdraw"
        let g = issued name (grant f 0L 2L)
        mapped name f g 0L 0L 2L
        zeroed name f 0L 2
        write name f (va 0L) (Array.create (2 * int page) 0xA5uy)
        mapped (name + " alias") f g 8L 1L -1L
        let sr = backing name f 0L
        if dropFirst then done' (name + ": drop") (drop f g)
        refs (name + ": before") sr (if dropFirst then 2 else 3)
        equal (name + ": charged") (f.Free - 3L) (remaining f 0L)
        done' name (withdraw f g)
        for index in [ 0L; 1L; 8L ] do unmapped name f index
        refs (name + ": freed") sr 0
        equal (name + ": refunded") (f.Free - 1L) (remaining f 0L)
        denied (name + ": map") (map f g 0L 0L 1L)
        denied (name + ": unmap") (unmap f 0L)
        denied (name + ": drop again") (drop f g)
        denied (name + ": again") (withdraw f g)
        refs (name + ": freed once") sr 0
        equal (name + ": refunded once") (f.Free - 1L) (remaining f 0L)

    refs "other grant" keptBacking 2
    equal "other contents" [| 9uy |] (read "kept" f (va 50L) 1)
    finish "withdraw" f
    refs "withdraw: other backing" keptBacking 0

let testRevokeScope () =
    let f = start ()
    let a = issued "a" (derive f 0L 10L)
    let b = issued "b" (derive f a 6L)
    let c = issued "c" (derive f b 2L)
    let sibling = issued "sibling" (derive f 0L 2L)
    let inA = issued "grant in a" (grant f a 1L)
    let inB = issued "grant in b" (grant f b 2L)
    let dropped = issued "dropped grant in b" (grant f b 1L)
    let inC = issued "grant in c" (grant f c 2L)
    let beside = issued "grant in sibling" (grant f sibling 1L)
    mapped "a" f inA 0L 0L 1L
    mapped "b" f inB 10L 0L 2L
    mapped "b alias" f inB 20L 0L -1L
    mapped "dropped" f dropped 30L 0L 1L
    mapped "c" f inC 40L 0L -2L
    mapped "sibling" f beside 50L 0L 1L
    let backingA, backingB = backing "a" f 0L, backing "b" f 10L
    let backingDropped, backingC = backing "dropped" f 30L, backing "c" f 40L
    let backingBeside = backing "sibling" f 50L
    done' "drop in b" (drop f dropped)

    denied "revoke the root scope" (revoke f 0L)
    equal "root scope survives" (f.Free - 12L) (remaining f 0L)

    let stale name scopes grants =
        for scope in scopes do
            denied (name + ": remaining") (remaining f scope)
            denied (name + ": derive") (derive f scope 1L)
            denied (name + ": grant") (grant f scope 1L)
            denied (name + ": revoke") (revoke f scope)
        for id in grants do
            denied (name + ": map") (map f id 60L 0L 1L)
            denied (name + ": drop") (drop f id)
            denied (name + ": withdraw") (withdraw f id)

    done' "revoke b" (revoke f b)
    for index in [ 10L; 11L; 20L; 30L; 40L; 41L ] do unmapped "revoked" f index
    for index in [ 10L; 20L; 30L; 40L ] do denied "unmap a revoked mapping" (unmap f index)
    let gone name =
        refs (name + ": b") backingB 0
        refs (name + ": dropped") backingDropped 0
        refs (name + ": c") backingC 0
    gone "revoke"
    equal "a gets b's budget back" 9L (remaining f a)
    stale "b and c" [ b; c ] [ inB; dropped; inC ]
    refs "a is unaffected" backingA 2
    refs "sibling is unaffected" backingBeside 2
    equal "sibling still mapped" (Some U.ReadWrite) (perm f (va 50L))

    // Later IDs must not revive the stale ones.
    let again = issued "new scope" (derive f a 6L)
    check "scope ID is fresh" (again <> b && again <> c)
    let regrant = issued "new grant" (grant f again 2L)
    check "grant ID is fresh" (regrant <> inB && regrant <> dropped && regrant <> inC)
    mapped "revoked destination" f regrant 10L 0L 2L
    zeroed "revoked destination" f 10L 2
    stale "after reuse" [ b; c ] [ inB; dropped; inC ]

    done' "revoke a" (revoke f a)
    equal "root gets a's budget back" (f.Free - 2L) (remaining f 0L)
    stale "a" [ a; again ] [ inA; regrant ]
    refs "a freed" backingA 0
    gone "freed once"
    refs "sibling outlives a" backingBeside 2
    finish "scopes" f
    refs "scopes: sibling freed" backingBeside 0
    gone "after close"

let testLaunchRevoked () =
    let f = start ()
    let scope = issued "scope" (derive f 0L 4L)
    let g = issued "grant" (grant f scope 2L)
    let other = issued "other grant" (grant f 0L 1L)
    mapped "grant" f g 0L 0L 1L
    mapped "other" f other 8L 0L -1L
    let sr, otherBacking = backing "grant" f 0L, backing "other" f 8L

    // Each of these is valid until the root is revoked.
    Launch.revoke f.Root
    denied "revoked: remaining" (remaining f 0L)
    denied "revoked: scope remaining" (remaining f scope)
    denied "revoked: derive" (derive f 0L 1L)
    denied "revoked: grant" (grant f 0L 1L)
    denied "revoked: map" (map f g 4L 1L 1L)
    unmapped "revoked: map" f 4L
    denied "revoked: unmap" (unmap f 0L)
    denied "revoked: drop" (drop f g)
    denied "revoked: withdraw" (withdraw f other)
    denied "revoked: revoke" (revoke f scope)
    untouched "revoked" f

    // Closing must still work, since nothing else can return these pages.
    finish "revoked" f
    refs "revoked: grant freed once" sr 0
    refs "revoked: other freed once" otherBacking 0

let testClose () =
    let f = start ()
    let a = issued "a" (derive f 0L 8L)
    let b = issued "b" (derive f a 4L)
    let g = issued "mapped grant" (grant f b 2L)
    let dropped = issued "dropped grant" (grant f a 1L)
    let idle = issued "unmapped grant" (grant f 0L 3L)
    mapped "writable" f g 0L 0L 2L
    mapped "read-only" f g 8L 0L -2L
    mapped "dropped" f dropped 16L 0L 1L
    let sr, droppedBacking = backing "writable" f 0L, backing "dropped" f 16L
    done' "drop" (drop f dropped)
    EnvMemory.close f.Space
    refs "close frees a mapped grant" sr 0
    refs "close frees a dropped grant" droppedBacking 0
    denied "closed: scope" (remaining f a)
    denied "closed: map" (map f idle 0L 0L 1L)
    denied "closed: unmap" (unmap f 0L)
    denied "closed: drop" (drop f idle)
    denied "closed: withdraw" (withdraw f idle)
    denied "closed: revoke" (revoke f a)
    finish "close" f
    refs "mapped grant freed once" sr 0
    refs "dropped grant freed once" droppedBacking 0

/// A Space reaches only its own process, whatever numbers it is given.
let testIsolation () =
    let f, other = start (), start ()
    let scope = issued "scope" (derive f 0L 2L)
    let g = issued "grant" (grant f scope 1L)
    mapped "grant" f g 0L 0L 1L
    let sr = backing "grant" f 0L
    // The other Space has issued nothing, so no positive number names anything in it.
    denied "foreign scope" (remaining other scope)
    denied "foreign scope: revoke" (revoke other scope)
    denied "foreign grant: map" (map other g 0L 0L 1L)
    denied "foreign grant: withdraw" (withdraw other g)
    denied "foreign mapping" (unmap other 0L)
    unmapped "other process" other 0L
    refs "grant is unaffected" sr 2

    let own = issued "own grant" (grant other 0L 1L)
    mapped "own grant" other own 0L 0L 1L
    write "own page" other (va 0L) [| 3uy |]
    zeroed "same address, other process" f 0L 1
    finish "other" other
    refs "grant outlives the other Space" sr 2
    equal "grant still mapped" (Some U.ReadWrite) (perm f (va 0L))
    finish "isolation" f
    refs "isolation: freed once" sr 0

testBudgets ()
testMapping ()
testRefusedAddresses ()
testDrop ()
testWithdraw ()
testRevokeScope ()
testLaunchRevoked ()
testClose ()
testIsolation ()

printfn "PASS=%d FAIL=%d" passed failed
if failed > 0 then exit 1
