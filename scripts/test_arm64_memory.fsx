// AArch64 physical page allocator (os/arch/arm64/pages.fs) and the physical address
// ceiling of the identity map (os/arch/arm64/memory.fs), run on the host layer's
// simulated memory (HostMem), where any access outside mapped RAM faults.
//   dotnet fsi scripts/test_arm64_memory.fsx
#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs" "../os/arch/arm64/platform.fs" "../os/arch/arm64/FdtRanges.fs" "../os/arch/arm64/hal.fs" "../os/arch/arm64/hw.fs" "../os/mem.fs" "../os/arch/arm64/abi.fs" "../os/page_scalar.fs" "../os/arch/arm64/pages.fs" "../os/arch/arm64/memory.fs"

open System
open HostLayer

let mutable checks = 0
let failures = ResizeArray<string>()
let mutable current = ""
let equal what expected actual =
    checks <- checks + 1
    if expected <> actual then failures.Add(sprintf "%s: %s expected %A, got %A" current what expected actual)

let pages n = n * 4096UL
let ramPages n = uint64 (HostMem.allocPhys (int64 (pages n)))
let fill (value: uint64) (page: uint64) =
    for off in 0L .. 8L .. 4088L do HostMem.writePhys (int64 page + off) 8 (int64 value) (int64 page)
let holds (value: uint64) (page: uint64) =
    Seq.forall (fun off -> HostMem.readPhys (int64 page + off) 8 (int64 page) = int64 value) (seq { 0L .. 8L .. 4088L })
let garbage = 0xA5A5A5A5A5A5A5A5UL

/// Run on an empty machine holding only a state page, dirty before reset.
let test name body =
    current <- name
    try
        HostMem.reset ()
        let state = ramPages 1UL
        fill garbage state
        ArmPages.reset state
        body state
    with error -> failures.Add(sprintf "%s: threw %s" name (error.ToString()))

// ---- Banks and reservations (only the state page is mapped) ----

let hex (first: uint64, stop: uint64) = sprintf "%x-%x" first stop
let runs state =
    List.init (int (min 1000UL (ArmPages.runCount state))) (fun i ->
        ArmPages.runBase state (uint64 i), ArmPages.runEnd state (uint64 i))
let expectRuns what expected state = equal what (List.map hex expected) (List.map hex (runs state))
let addBank state (first, size) = equal (sprintf "addBank %x+%x" first size) true (ArmPages.addBank state first size)
let exclude state (first, size) = equal (sprintf "exclude %x+%x" first size) true (ArmPages.exclude state first size)
let rotations items = List.init (List.length items) (fun i -> List.skip i items @ List.take i items)
let orders items = rotations items @ rotations (List.rev items)

test "empty" (expectRuns "runs" [])

let banks =
    [ 0x140000000UL, 0x4000UL          // above 4 GiB, separate
      0x40000000UL, 0x4000UL
      0x40004000UL, 0x4000UL           // adjacent
      0x40006000UL, 0x6000UL           // overlapping
      0x40001000UL, 0x1000UL           // contained
      0x40000000UL, 0x4000UL ]         // duplicate
for order in orders banks do
    test "bank coalescing" (fun state ->
        List.iter (addBank state) order
        expectRuns "runs" [ 0x40000000UL, 0x4000C000UL; 0x140000000UL, 0x140004000UL ] state)

test "bank bridging two runs" (fun state ->
    List.iter (addBank state) [ 0x10000UL, 0x2000UL; 0x14000UL, 0x2000UL; 0x12000UL, 0x2000UL ]
    expectRuns "runs" [ 0x10000UL, 0x16000UL ] state)

test "bank rounds inward" (fun state ->
    addBank state (0x10001UL, 0x3FFEUL)
    expectRuns "runs" [ 0x11000UL, 0x13000UL ] state)
test "bank holding no whole page" (fun state ->
    ArmPages.addBank state 0x10800UL 0x1000UL |> ignore
    expectRuns "runs" [] state)
test "page zero is not usable" (fun state ->
    addBank state (0UL, 0x3000UL)
    expectRuns "runs" [ 0x1000UL, 0x3000UL ] state)
test "bank ending at the 39-bit limit" (fun state ->
    addBank state (0x7FFFFFE000UL, 0x2000UL)
    expectRuns "runs" [ 0x7FFFFFE000UL, 0x8000000000UL ] state)

for first, size in
    [ 0x7FFFFFF000UL, 0x2000UL
      0x8000000000UL, 0x1000UL
      0x40000000UL, UInt64.MaxValue
      0xFFFFFFFFFFFFF000UL, 0x1000UL
      0xFFFFFFFFFFFFF000UL, 0x3000UL ] do
    test "bad bank" (fun state ->
        equal (sprintf "addBank %x+%x" first size) false (ArmPages.addBank state first size))

let withBank name body =
    test name (fun state ->
        addBank state (0x100000UL, 0x10000UL)
        body state)

let reservations =
    [ 0x102800UL, 0x2000UL             // image: unaligned at both ends
      0x104FFFUL, 2UL                  // DTB: two bytes across a page boundary, overlapping the image
      0x0FF000UL, 0x1001UL             // firmware: starts below the bank
      0x10A000UL, 0x2000UL             // initrd
      0x10B000UL, 0x2000UL             // overlapping the initrd
      0x10A000UL, 0x2000UL             // duplicate
      0x10F000UL, 0x5000UL ]           // runs past the bank
for order in orders reservations do
    withBank "overlapping reservations" (fun state ->
        List.iter (exclude state) order
        expectRuns "runs"
            [ 0x101000UL, 0x102000UL; 0x106000UL, 0x10A000UL; 0x10D000UL, 0x10F000UL ] state)

withBank "reservations outside every bank" (fun state ->
    List.iter (exclude state)
        [ 0UL, 1UL
          0x0FF000UL, 0x1000UL
          0x110000UL, 1UL
          0x8000000000UL, 0x1000UL
          0xFFFFFFFFFFFFF000UL, 0x1000UL    // the last page
          UInt64.MaxValue, 1UL ]            // the last byte
    expectRuns "runs" [ 0x100000UL, 0x110000UL ] state)
withBank "reservation up to the last byte" (fun state ->
    exclude state (0x108001UL, UInt64.MaxValue - 0x108000UL)
    expectRuns "runs" [ 0x100000UL, 0x108000UL ] state)
withBank "reservation of a whole bank" (fun state ->
    exclude state (0x100001UL, 0xFFFEUL)
    expectRuns "runs" [] state)
withBank "reservation across banks" (fun state ->
    addBank state (0x200000UL, 0x4000UL)
    exclude state (0x10E000UL, 0xF3000UL)
    expectRuns "runs" [ 0x100000UL, 0x10E000UL; 0x201000UL, 0x204000UL ] state)

for first, size in
    [ 0x102000UL, 0UL
      0x102000UL, UInt64.MaxValue
      UInt64.MaxValue, 2UL
      0xFFFFFFFFFFFFF000UL, 0x1001UL ] do
    withBank "bad reservation" (fun state ->
        equal (sprintf "exclude %x+%x" first size) false (ArmPages.exclude state first size))

// However many runs fit, an accepted reservation must be honoured.
test "fragmentation" (fun state ->
    let first = 0x40000000UL
    addBank state (first, pages 2048UL)
    let accepted =
        [ 1UL .. 2UL .. 2045UL ]
        |> List.map (fun i -> first + pages i)
        |> List.takeWhile (fun page -> ArmPages.exclude state page 1UL)
    let found = runs state
    equal "sorted, disjoint, nonempty" true
        (found |> List.forall (fun (b, e) -> b < e) && found |> List.pairwise |> List.forall (fun ((_, e), (b, _)) -> e < b))
    equal "accepted reservations still usable" []
        (accepted |> List.filter (fun page -> found |> List.exists (fun (b, e) -> page >= b && page < e))))

// ---- Allocation ----

/// Take single pages until exhaustion, stopping if more than limit come out.
let drain take limit =
    let taken = ResizeArray<uint64>()
    let mutable page = take ()
    while page <> 0UL && taken.Count <= limit do
        taken.Add page
        page <- take ()
    List.ofSeq taken
let allocAll state limit = drain (fun () -> ArmPages.allocPages state 1UL) limit

test "permanent page exhaustion" (fun state ->
    let ram = ramPages 6UL
    addBank state (ram, pages 6UL)
    exclude state (ram + pages 2UL, pages 1UL)
    HostMem.freePhys (int64 (ram + pages 2UL)) 4096L
    let taken = drain (fun () -> ArmPages.takePage state) 6
    equal "pages" [ for i in [ 0UL; 1UL; 3UL; 4UL; 5UL ] -> ram + pages i ] (List.sort taken)
    equal "takePage again" 0UL (ArmPages.takePage state)
    equal "freeze" 0UL (ArmPages.freeze state)
    equal "freePages" 0UL (ArmPages.freePages state)
    equal "allocPages" 0UL (ArmPages.allocPages state 1UL))

type Machine =
    { State: uint64; Ram: uint64; High: uint64
      Usable: uint64 list; Permanent: uint64 list
      /// Every page the allocator gave out, in order; nothing is free.
      Held: uint64 list }

/// Two banks (300 and 8 pages, one unmapped page apart) with reserved pages 3 and
/// 100..104 unmapped, so touching a hole faults. Two pages are permanent and all
/// the rest allocated. Each owned page is filled with its own address, so an
/// allocator that keeps metadata in a page it gave out breaks.
let withMachine name body =
    test name (fun state ->
        let ram, high = ramPages 300UL, ramPages 8UL
        let all = [ for i in 0UL .. 299UL -> ram + pages i ] @ [ for i in 0UL .. 7UL -> high + pages i ]
        List.iter (fill garbage) all
        let holes = [ for i in 3UL :: [ 100UL .. 104UL ] -> ram + pages i ]
        for hole in holes do HostMem.freePhys (int64 hole) 4096L
        addBank state (high, pages 8UL)
        addBank state (ram, pages 300UL)
        exclude state (ram + pages 100UL + 1UL, pages 4UL)    // ends one byte into page 104
        exclude state (ram + pages 3UL + 8UL, 1UL)
        let usable = List.except holes all
        let permanent = List.init 2 (fun _ -> ArmPages.takePage state)
        List.iter (fun page -> fill page page) permanent
        let free = ArmPages.freeze state
        equal "freePages after freeze" free (ArmPages.freePages state)
        let held = allocAll state 308
        equal "pages allocated" free (uint64 held.Length)
        equal "pages given out twice" [] ((permanent @ held) |> List.countBy id |> List.filter (fun (_, n) -> n > 1))
        equal "pages outside usable RAM" [] (List.except usable (permanent @ held))
        List.iter (fun page -> fill page page) held
        body { State = state; Ram = ram; High = high; Usable = usable; Permanent = permanent; Held = held }
        equal "owned pages overwritten" []
            (permanent |> List.filter (fun page -> not (holds page page))))

let expectFree m count = equal "freePages" count (ArmPages.freePages m.State)
let expectAlloc m count expected =
    equal (sprintf "allocPages %d" count) expected (ArmPages.allocPages m.State count)
let expectRelease m expected addr count =
    equal (sprintf "releasePages ram+%x, %d" (addr - m.Ram) count) expected (ArmPages.releasePages m.State addr count)
/// First of n contiguous held pages.
let stretch n m =
    let held = set m.Held
    m.Held |> List.find (fun page -> Seq.forall (fun i -> held.Contains(page + pages i)) (seq { 1UL .. n - 1UL }))

withMachine "exhaustion and reuse" (fun m ->
    equal "first-fit order" (List.sort m.Held) m.Held
    equal "second bank used" true (m.Held |> List.exists (fun page -> page >= m.High))
    expectFree m 0UL
    expectAlloc m 1UL 0UL
    for page in List.rev m.Held do expectRelease m true page 1UL
    expectFree m (uint64 m.Held.Length)
    equal "pages after reuse" m.Held (allocAll m.State 308)
    expectFree m 0UL)

// 130 pages cross at least two 64-bit words wherever they start.
withMachine "contiguous ranges" (fun m ->
    let first = stretch 130UL m
    expectRelease m true first 130UL
    expectFree m 130UL
    expectAlloc m 131UL 0UL
    expectFree m 130UL
    expectAlloc m 130UL first
    expectFree m 0UL
    // Two gaps: a request skips the first only if it does not fit.
    expectRelease m true (first + pages 10UL) 3UL
    expectRelease m true (first + pages 60UL) 10UL
    expectAlloc m 4UL (first + pages 60UL)
    expectAlloc m 3UL (first + pages 10UL)
    expectAlloc m 7UL 0UL
    expectAlloc m 6UL (first + pages 64UL)
    expectFree m 0UL
    let outside = m.Held |> List.filter (fun page -> page < first || page >= first + pages 130UL)
    equal "held pages overwritten" [] (outside |> List.filter (fun page -> not (holds page page))))

withMachine "no allocation across a hole" (fun m ->
    // The nearest held pages: the allocator's metadata may sit next to the hole.
    let below = m.Held |> List.filter (fun page -> page < m.Ram + pages 100UL) |> List.max
    let above = m.Held |> List.filter (fun page -> page >= m.Ram + pages 105UL) |> List.min
    expectRelease m true below 1UL
    expectRelease m true above 1UL
    expectAlloc m 2UL 0UL
    expectAlloc m 7UL 0UL
    expectAlloc m 1UL below
    expectAlloc m 1UL above
    expectAlloc m 1UL 0UL)

withMachine "bad allocation counts" (fun m ->
    expectRelease m true (stretch 2UL m) 2UL
    for count in [ 0UL; 1UL <<< 52; (1UL <<< 52) + 1UL; UInt64.MaxValue ] do expectAlloc m count 0UL
    expectFree m 2UL)

withMachine "hostile releases" (fun m ->
    let first = stretch 5UL m
    let metadata = List.except (m.Permanent @ m.Held) m.Usable
    let bad =
        [ yield 0UL, 1UL
          yield first + 1UL, 1UL
          yield first + 2048UL, 1UL
          yield first, 0UL
          for count in [ 1UL <<< 52; (1UL <<< 52) + 1UL; UInt64.MaxValue ] do yield first, count
          yield m.State, 1UL
          yield m.Ram - pages 1UL, 2UL              // from below the first bank
          yield m.Ram + pages 3UL, 1UL              // reserved
          yield m.Ram + pages 100UL, 5UL
          yield m.Ram + pages 99UL, 7UL             // across a reservation
          yield m.Ram + pages 299UL, 3UL            // across the gap between banks
          yield m.High + pages 7UL, 2UL             // past the last bank
          yield 0x8000000000UL, 1UL
          yield 0xFFFFFFFFFFFFF000UL, 1UL
          yield 0xFFFFFFFFFFFFF000UL, 2UL
          for page in m.Permanent @ metadata do yield page, 1UL ]
    for addr, count in bad do
        expectRelease m false addr count
        expectFree m 0UL
    expectAlloc m 1UL 0UL)

withMachine "releases are all or nothing" (fun m ->
    let first = stretch 130UL m
    for free in [ 0UL; 2UL; 64UL; 129UL ] do
        let page = first + pages free
        expectRelease m true page 1UL
        expectRelease m false page 1UL
        expectRelease m false first 130UL
        expectFree m 1UL
        expectAlloc m 1UL page
        expectAlloc m 1UL 0UL
    expectRelease m true first 130UL
    expectFree m 130UL)

// ---- Physical address ceiling ----

current <- "physical limit"
for ips, limit in
    [ 0UL, 0x100000000UL
      1UL, 0x1000000000UL
      2UL, 0x8000000000UL              // 40-bit CPU, capped by the 39-bit VA
      3UL, 0UL
      5UL, 0UL
      0x100000001UL, 0UL               // valid in the low half only
      UInt64.MaxValue, 0UL ] do
    equal (sprintf "ips %x" ips) limit (ArmMemory.physicalLimit ips)

current <- "range containment"
// Whether the range fits for IPS 0, 1 and 2.
for start, size, fits in
    [ 0UL, 1UL, [ true; true; true ]
      0x40000000UL, 0UL, [ false; false; false ]
      0xFFFFF000UL, 0x1000UL, [ true; true; true ]            // ends exactly at 4 GiB
      0xFFFFF000UL, 0x1001UL, [ false; true; true ]
      0x40000000UL, 0x100000000UL, [ false; true; true ]
      0x100000000UL, 0x1000UL, [ false; true; true ]
      0xFFFFFF000UL, 0x1000UL, [ false; true; true ]          // ends exactly at 36 bits
      0xFFFFFF000UL, 0x1001UL, [ false; false; true ]
      0x1000000000UL, 1UL, [ false; false; true ]
      0UL, 0x8000000000UL, [ false; false; true ]
      0x7FFFFFF000UL, 0x1000UL, [ false; false; true ]        // ends exactly at 39 bits
      0x7FFFFFF000UL, 0x1001UL, [ false; false; false ]
      0x8000000000UL, 1UL, [ false; false; false ]
      0x40000000UL, UInt64.MaxValue, [ false; false; false ]  // end wraps
      0x40000000UL, 0xFFFFFFFFC0001000UL, [ false; false; false ] // end wraps to 0x1000
      0xFFFFFFFFFFFFF000UL, 0x1000UL, [ false; false; false ] ] do
    equal (sprintf "%x+%x" start size) fits
        [ for ips in 0UL .. 2UL -> ArmMemory.rangeFits start size (ArmMemory.physicalLimit ips) ]

// The host cannot serve a device tree at its physical address, so a fault means that prepare
// accepted the image and DTB addresses and began to parse.
let parses imageStart dtb ips =
    HostMem.reset ()
    let dataStart = imageStart + 0x1000UL
    try
        let root = ArmMemory.prepare dataStart dtb imageStart dataStart (imageStart + 0x2000UL) ips
        equal (sprintf "root for image %x, dtb %x, ips %x" imageStart dtb ips) 0UL root
        false
    with HostFault _ -> true

current <- "prepare"
for imageStart, dtb, expected in
    [ 0x40000000UL, 0x48000000UL, [ true; true; true; false ]
      0xFFFFE000UL, 0x48000000UL, [ true; true; true; false ]     // image ends exactly at 4 GiB
      0xFFFFF000UL, 0x48000000UL, [ false; true; true; false ]
      0xFFFFFE000UL, 0x48000000UL, [ false; true; true; false ]   // exactly at 36 bits
      0xFFFFFF000UL, 0x48000000UL, [ false; false; true; false ]
      0x7FFFFFF000UL, 0x48000000UL, [ false; false; false; false ]
      0x40000000UL, 0xFFFFF000UL, [ true; true; true; false ]
      0x40000000UL, 0xFFFFFFF8UL, [ false; true; true; false ]    // no room for a DTB header
      0x40000000UL, 0x100000000UL, [ false; true; true; false ]
      0x40000000UL, 0xFFFFFFFF8UL, [ false; false; true; false ]
      0x40000000UL, 0x1000000000UL, [ false; false; true; false ]
      0x40000000UL, 0x7FFFFFFFF8UL, [ false; false; false; false ]
      0x40000000UL, 0x8000000000UL, [ false; false; false; false ] ] do
    equal (sprintf "image %x, dtb %x reaches the parser" imageStart dtb) expected
        [ for ips in 0UL .. 3UL -> parses imageStart dtb ips ]

// ---- Result ----

if failures.Count > 0 then
    for failure in Seq.truncate 40 failures do eprintfn "FAIL: %s" failure
    eprintfn "%d failures in %d checks" failures.Count checks
    exit 1
printfn "arm64 memory: %d checks passed" checks
