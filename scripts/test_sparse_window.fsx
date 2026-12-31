// The private user windows of PML4[1]: os/page.fs over the software MMU.
//   dotnet fsi --define:ADDR64 --define:RBT scripts/test_sparse_window.fsx
#load "../os/rbt_prelude.fs" "vheap_host.fs"
#load "../os/rc_attrs.fs" "../os/units.fs" "../os/raw.fs" "../os/addr.fs" "../os/arch/x64/hw.fs" "../os/arch/x64/pci.fs" "../os/time.fs" "../os/hw.fs"
#load "../os/mem.fs" "../os/arch/x64/stubs.fs" "../os/rt_str.fs" "../os/base.fs" "../os/arch/x64/cpuinfo.fs" "../os/rt_boot.fs" "../os/arch/x64/boot.fs"
#load "../os/pci.fs" "../os/ioapic.fs" "../os/page_scalar.fs" "../os/page.fs" "../os/arch/x64/mmu.fs"

let mutable checks = 0
let equal name (expected: 'a) (actual: 'a) =
    checks <- checks + 1
    if expected <> actual then failwithf "FAIL: %s: expected %A, got %A" name expected actual

let userBase = 0x8000000000L
let userLimit = 0x8040000000L
let sparseBase = 0x8100000000L
let sparseLimit = 0x8300000000L
let pagesIn (start: int64) (finish: int64) = (finish - start) / 4096L

// A firmware 1 GiB supervisor leaf at PDPT index 4, the start of the sparse
// window. Fixed low frames: the kernel allocator starts at 16 MiB.
let firmwarePdpt = 0x8000L
let firmwareLeaf = sparseBase ||| 0x83L
let pdpte i = phys64 ((phys64 (cr3 + 8L) &&& 0x000FFFFFFFFFF000L) + int64 i * 8L)

let mutable pool = Unchecked.defaultof<PagePool>

/// Reset the machine, append (type, address, pages) to its UEFI map, start the
/// allocator. `gop` is the boot framebuffer: address, pixels per line, lines.
let startGop gop firmwareMapping (extra: (int * int64 * int64) list) =
    System.Array.Clear(ram, 0, ram.Length)
    for t in tlb do t.Clear()
    boot ()
    match gop with
    | Some (fb: int64, stride: int, height: int) ->
        ptrWrite64 0x3000L fb
        ptrWrite32 0x3010L stride
        ptrWrite32 0x3014L height
        ptrWrite32 0x3018L stride
        ptrWrite32 0x3020L 0x474F5021
    | None -> ()
    for i, (kind, phys, pages) in List.indexed extra do
        let d = 0x1000L + int64 (i + 1) * 48L
        ptrWrite64 d (int64 kind)
        ptrWrite64 (d + 8L) phys
        ptrWrite64 (d + 24L) pages
    ptrWrite64 0x3058L (int64 (1 + extra.Length))
    if firmwareMapping then
        ptrWrite64 (cr3 + 8L) (firmwarePdpt ||| 3L)
        ptrWrite64 (firmwarePdpt + 32L) firmwareLeaf
    pool <- pageInit ()
let start firmwareMapping extra = startGop None firmwareMapping extra

let map a = pageMapIdentity4kP (paddrOf a)
let range a bytes = pageMapIdentityRangeP (paddrOf a) bytes
let rangeWb a bytes = pageMapIdentityRangeWbP (paddrOf a) bytes
let frame a = walk a &&& 0x000FFFFFFFFFF000L
let owned () = List.filter pageSparsePdpt [ -1 .. 512 ]
let denied name a =
    equal (name + " denied") 0 (map a)
    equal (name + " unmapped") 0L (walk a)
let mapped name a =
    equal (name + " allowed") 1 (map a)
    equal (name + " identity") a (frame a)

equal "exported bounds" (sparseBase, sparseLimit) (pageSparseBase, pageSparseLimit)
/// The desktop's opt-in. pageInit alone must never have activated the window.
let activate name expected =
    equal (name + ": inactive until opt-in") [] (owned ())
    pageEnableSparse true
    equal name (if expected then [ 4 .. 11 ] else []) (owned ())

equal "nothing is owned before pageInit" [] (owned ())
activate "no activation before pageInit" false

// ---- default: inactive, and the window takes ordinary supervisor mappings ----
start false []
equal "inactive after pageInit" [] (owned ())
for name, a in [ "sparse first page", sparseBase; "sparse last page", sparseLimit - 4096L ] do
    mapped (name + " by default") a
equal "a range across the sparse base by default" 1 (range (sparseBase - 4096L) 8192)
equal "a WB range across the sparse limit by default" 1 (rangeWb (sparseLimit - 4096L) 8192)
denied "user first page by default" userBase
denied "user last page by default" (userLimit - 4096L)

// ---- enabled: both windows excluded, everything around them usable ----
start false []
activate "owned PDPT entries" true
for name, a in [ "user first page", userBase; "user last page", userLimit - 4096L
                 "sparse first page", sparseBase; "sparse middle", 0x8200000000L
                 "sparse last page", sparseLimit - 4096L ] do
    denied name a

// Crossing ranges are refused whole, before their legal pages are mapped.
for name, edge in [ "user base", userBase; "user limit", userLimit
                    "sparse base", sparseBase; "sparse limit", sparseLimit ] do
    for kind, mapRange in [ "UC", range; "WB", rangeWb ] do
        equal (sprintf "%s range across %s" kind name) 0 (mapRange (edge - 4096L) 8192)
    equal ("nothing mapped across " + name) (0L, 0L) (walk (edge - 4096L), walk edge)
equal "unaligned range reaching one byte into the window" 0 (range (sparseBase - 4096L) 4097)
pageWcPatReady <- true
equal "a WC range enclosing the sparse window" kptrNull
    (pageMapWcEarly (paddrOf (sparseBase - 0x200000L)) ((sparseLimit - sparseBase + 0x400000L) * 1L<bytes>))
pageWcPatReady <- false
equal "the WC range mapped nothing" 0L (walk (sparseBase - 0x200000L))

for name, a in [ "below the user window", userBase - 4096L
                 "gap first page", userLimit; "gap middle", 0x80A0000000L; "gap last page", sparseBase - 4096L
                 "above the sparse window", sparseLimit ] do
    mapped name a
equal "a range ending at the sparse base" 1 (range (sparseBase - 8192L) 8192)
equal "a range starting at the sparse limit" 1 (rangeWb sparseLimit 8192)
equal "neighbours left the owned entries empty" (List.replicate 8 0L) (List.map pdpte [ 4 .. 11 ])

// ---- the first call is final ----
pageEnableSparse false
equal "activation cannot be revoked" [ 4 .. 11 ] (owned ())
denied "sparse middle after a late refusal" 0x8200000000L
pageEnableSparse true
equal "activation is idempotent" [ 4 .. 11 ] (owned ())

start false []
pageEnableSparse false
activate "a BAR conflict cannot be overridden" false
mapped "sparse first page after a BAR conflict" sparseBase
denied "user first page after a BAR conflict" userBase

// ---- a supervisor mapping made before activation keeps the window off ----
let claims name expected request =
    start true []
    request ()
    activate name expected
let ok name value = equal name 1 value
for name, first, bytes, expected in
    [ "first page", sparseBase, 4096, false
      "last page", sparseLimit - 4096L, 4096, false
      "across the base", sparseBase - 4096L, 8192, false
      "one byte over the base", sparseBase - 4096L, 4097, false
      "across the limit", sparseLimit - 4096L, 8192, false
      "ending at the base", sparseBase - 8192L, 8192, true
      "starting at the limit", sparseLimit, 8192, true ] do
    claims ("UC range " + name) expected (fun () -> ok name (range first bytes))
    claims ("WB range " + name) expected (fun () -> ok name (rangeWb first bytes))
claims "UC page inside" false (fun () -> ok "UC page inside" (map 0x8200000000L))
equal "the earlier mapping survives" 0x8200000000L (frame 0x8200000000L)
mapped "its neighbour stays mappable" 0x8200001000L
claims "UC page in the gap" true (fun () -> ok "UC page in the gap" (map userLimit))

// The stack guard splits the firmware leaf; unguarding restores the page.
claims "stack guard inside" false (fun () ->
    equal "stack guard inside" true (pageTryStackGuard pool (paddrOf sparseBase)))
equal "the guard survives" 0L (walk sparseBase)
pageStackUnguard (paddrOf sparseBase)
equal "the guard is reclaimed" sparseBase (frame sparseBase)

// A WC request that fails (here on an aliased firmware leaf) still counts: its
// caller can go on using the firmware mapping.
pageWcPatReady <- true
claims "WC request inside" false (fun () ->
    ptrWrite64 (firmwarePdpt + 32L) 0x83L
    equal "aliased WC mapping refused" kptrNull (pageMapWcEarly (paddrOf sparseBase) 4096L<bytes>))
// A request refused for the user window maps nothing, so it claims nothing.
claims "WC request refused by the user window" true (fun () ->
    equal "WC across both windows refused" kptrNull
        (pageMapWcEarly (paddrOf userBase) ((sparseLimit - userBase) * 1L<bytes>)))
pageWcPatReady <- false

// ---- a firmware mapping without a descriptor is excluded, not destroyed ----
start true []
activate "firmware PDPT keeps the window owned" true
equal "covered by firmware, still refused" 0 (map sparseBase)
equal "firmware leaf preserved" firmwareLeaf (pdpte 4)

// ---- conflict: the sparse window is off and old mapping rules apply ----
start true [ 11, sparseBase, 1L ]
activate "MMIO conflict owns nothing" false
equal "firmware leaf preserved on conflict" firmwareLeaf (pdpte 4)
equal "existing firmware mapping accepted" 1 (map sparseBase)
equal "accepting it changes nothing" firmwareLeaf (pdpte 4)
mapped "sparse last page on conflict" (sparseLimit - 4096L)
equal "a range across the sparse limit on conflict" 1 (range (sparseLimit - 4096L) 8192)
denied "user first page on conflict" userBase
denied "user last page on conflict" (userLimit - 4096L)

// ---- which descriptors conflict ----
let decides name expected extra =
    start false extra
    activate name expected
for kind in 0 .. 14 do
    decides (sprintf "descriptor type %d inside" kind) (kind = 7) [ kind, 0x8200000000L, 1L ]
for name, first, pages in [ "last page", sparseLimit - 4096L, 1L
                            "one page over the base", sparseBase - 4096L, 2L
                            "enclosing", userBase, pagesIn userBase 0x8400000000L
                            "wrapping byte length", 0L, 1L <<< 52
                            "unsigned page count", 0L, -1L ] do
    decides ("conflict: " + name) false [ 6, first, pages ]
for name, first, pages in [ "ends at the base", sparseBase - 4096L, 1L
                            "starts at the limit", sparseLimit, 1L
                            "fills the gap", userLimit, pagesIn userLimit sparseBase
                            "empty", sparseBase, 0L ] do
    decides ("no conflict: " + name) true [ 11, first, pages ]
decides "a later harmless descriptor does not undo a conflict" false [ 5, sparseBase, 1L; 11, sparseLimit, 1L ]
decides "the decision follows the current map" true []

// ---- the boot framebuffer conflicts without any descriptor ----
// 1024 pixels per line are one 4 KiB page, so lines count pages.
for name, fb, lines, expected in
    [ "first page", sparseBase, 1, false
      "last page", sparseLimit - 4096L, 1, false
      "one page over the base", sparseBase - 4096L, 2, false
      "no geometry", sparseBase, 0, false
      "ends at the base", sparseBase - 4096L, 1, true
      "starts at the limit", sparseLimit, 1, true
      "below 4 GiB", 0xC0000000L, 768, true
      "absent", 0L, 0, true ] do
    startGop (Some (fb, 1024, lines)) false []
    activate ("framebuffer: " + name) expected

// ---- PCIe ECAM conflicts without any descriptor ----
// 1 MiB per bus, last bus inclusive. acpiInit installs it before pageInit.
let mib = 0x100000L
let savedEcam, savedBusEnd = paddrOf (int64 (pciEcamBase ())), pciEcamBusEnd
try
    for name, ecam, busEnd, expected in
        [ "first bus at the base", sparseBase, 0, false
          "all buses inside", 0x8200000000L, 255, false
          "last MiB", sparseLimit - mib, 0, false
          "across the limit", sparseLimit - mib, 255, false
          "inclusive last bus over the base", sparseBase - mib, 1, false
          "bus 255 over the base", sparseBase - 255L * mib, 255, false
          "one bus ends at the base", sparseBase - mib, 0, true
          "256 buses end at the base", sparseBase - 256L * mib, 255, true
          "starts at the limit", sparseLimit, 255, true
          "below 4 GiB", 0xE0000000L, 255, true
          "far above, end would wrap", 0x7FFFFFFFFFF00000L, 255, true
          "absent, stale bus count", 0L, 255, true ] do
        hwSetEcam (paddrOf ecam) busEnd
        start false []
        activate ("ECAM: " + name) expected

    // The other checks still apply beside a harmless ECAM, and the reverse.
    hwSetEcam (paddrOf 0xE0000000L) 255
    decides "harmless ECAM, conflicting descriptor" false [ 11, sparseBase, 1L ]
    startGop (Some (sparseBase, 1024, 1)) false []
    activate "harmless ECAM, conflicting framebuffer" false
    hwSetEcam (paddrOf sparseBase) 0
    decides "conflicting ECAM, harmless descriptor" false [ 11, sparseLimit, 1L ]

    // After the veto the kernel can still map the ECAM pages themselves.
    mapped "ECAM first page after the veto" sparseBase
    mapped "ECAM last page after the veto" (sparseBase + mib - 4096L)
    denied "user first page after an ECAM veto" userBase
finally
    hwSetEcam savedEcam savedBusEnd
equal "ECAM configuration restored" (savedEcam, savedBusEnd) (paddrOf (int64 (pciEcamBase ())), pciEcamBusEnd)
decides "the ECAM veto follows the current configuration" true []

// ---- PCI BAR bases, by address alone ----
for name, bar, expected in
    [ "unassigned", 0L, false
      "unassigned with flags", 0xCL, false
      "32-bit", 0xFE000000L, false
      "highest 32-bit", 0xFFFFFFF0L, false
      "512 GiB at 256 GiB", 0x4000000000L, false
      "just below the user window", 0x7FFFFFF000L, false
      "aligned lower base", 0x8000000000L, true
      "aligned lower base with flags", 0x800000000CL, true
      "1 page above the lower base", 0x8000001000L, false
      "gap, ends at the base at most", 0x8080000000L, false
      "gap, last page", sparseBase - 4096L, false
      "gap, last page with flags", sparseBase - 4096L + 0xCL, false
      "sparse base", sparseBase, true
      "sparse base with flags", sparseBase + 0xCL, true
      "sparse middle", 0x8200000000L, true
      "sparse last page", sparseLimit - 4096L, true
      "sparse limit", sparseLimit, false
      "far above", 0x380000000000L, false
      "sign bit", System.Int64.MinValue, false ] do
    equal ("BAR " + name) expected (pageSparseBarConflict bar)

printfn "PASS: test_sparse_window (%d checks)" checks
