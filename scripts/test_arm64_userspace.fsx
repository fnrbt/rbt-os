// AArch64 EL0 address spaces (os/arch/arm64/userspace.fs), built on the host layer's
// simulated memory (HostMem) and checked by walking the real descriptors.
//   dotnet fsi scripts/test_arm64_userspace.fsx
#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs" "../os/arch/arm64/abi.fs" "../os/page_scalar.fs" "../os/arch/arm64/pages.fs"
#load "../os/arch/arm64/user_layout.fs" "../os/arch/arm64/user_image.fs" "../os/arch/arm64/userspace.fs"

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
let read (pa: uint64) = uint64 (HostMem.readPhys (int64 pa) 8 (int64 pa))
let write (pa: uint64) (value: uint64) = HostMem.writePhys (int64 pa) 8 (int64 value) (int64 pa)
let words (page: uint64) = Array.init 512 (fun i -> read (page + 8UL * uint64 i))
let fill (value: uint64) (page: uint64) = for i in 0UL .. 511UL do write (page + 8UL * i) value
let garbage = 0xA5A5A5A5A5A5A5A5UL

/// Compare two tables or pages, reporting the indices of the words that differ.
let sameWords what (expected: uint64[]) (actual: uint64[]) =
    equal (what + " (differing words)") [] [ for i in 0 .. 511 do if expected[i] <> actual[i] then yield i ]

// ---- Expected layout ----

let textVa = 0x4000000000UL
let dataVa = 0x4000011000UL
let stackVa = 0x4000013000UL
let grantVa = 0x4000019000UL
let imageVa = 0x4000020000UL    // 8 text pages, 1 constant page, 1 data page
let windowVa = 0x4000400000UL   // 1 MiB of heap, then 1 MiB of stack
let imagePages = 10UL
let sourcePages = 2UL * (imagePages + 1UL) // each source includes an unmapped metadata page
let serviceOffset = pages (imagePages + 1UL)
let windowPages = 512UL

let addressMask = 0x0000FFFFFFFFF000UL
let softwareMask = 0x0780000000000000UL    // bits 58:55, ignored by hardware
let tableMask = 0xF800000000000003UL       // type and hierarchical permission bits

let pxn = 1UL <<< 53
let uxn = 1UL <<< 54
/// Page descriptor, MAIR index 0, EL0 access, Inner Shareable, AF, nG.
let userPage = 3UL ||| (1UL <<< 6) ||| (3UL <<< 8) ||| (1UL <<< 10) ||| (1UL <<< 11)
let textBits = userPage ||| (1UL <<< 7) ||| pxn    // AP[2]: read-only
let dataBits = userPage ||| pxn ||| uxn
let grantedBits = dataBits ||| (1UL <<< 7)         // read-only data

/// Table index of a VA with 4 KiB pages and 39-bit addresses (walks start at level 1).
let index level (va: uint64) = int (va >>> (39 - 9 * level)) &&& 511

/// Task 1 is the client, task 2 the service. Only the client starts with the grant page.
let layout tag textPages =
    [ for i in 0UL .. textPages - 1UL do yield textVa + pages i, textBits
      yield dataVa, dataBits
      for i in 0UL .. 3UL do yield stackVa + pages i, dataBits
      if tag = 1UL then yield grantVa, dataBits
      for i in 0UL .. 7UL do yield imageVa + pages i, textBits
      yield imageVa + pages 8UL, dataBits ||| (1UL <<< 7)
      yield imageVa + pages 9UL, dataBits
      for i in 0UL .. windowPages - 1UL do yield windowVa + pages i, dataBits ]

/// Pages just outside the managed ranges.
let managedGuards =
    [ imageVa - pages 1UL; imageVa + pages imagePages; windowVa - pages 1UL; windowVa + pages windowPages ]

/// Two tasks, each with four tables, one data page, four stack pages, the text, the managed image and the
/// managed window, plus the grant page.
let needed textPages = 2UL * (9UL + textPages + imagePages + windowPages) + 1UL

// ---- Fixture ----

type Machine =
    { Boot: uint64; Kernel: uint64; KernelL2: uint64; State: uint64
      Ram: uint64; RamEnd: uint64; Free: uint64
      Text: uint64; TextPages: uint64; Image: uint64 }

/// What is behind the free pages. Any access to an Absent one throws, which suits builds that must fail.
type FreeRam = Dirty | Zeroed | Absent

/// Restart the allocator with `free` free pages. One more page, at `ram`, holds its bitmap.
let stock state ram free =
    ArmPages.reset state
    equal "fixture: addBank" true (ArmPages.addBank state ram (pages (free + 1UL)))
    equal "fixture: free pages" free (ArmPages.freeze state)

/// Independent linked layouts with different program and runtime ends. Tag the
/// contents of every section so selecting the other role or copying only text fails.
let sourceImage pa (role: uint64) programBytes textEnd =
    let salt = role <<< 56
    let metadata = pa + pages imagePages
    write pa (imageVa + 16UL + programBytes)
    write (pa + 8UL) (imageVa + 16UL)
    for off in 16UL .. 8UL .. pages imagePages - 8UL do
        write (pa + off) (if off < textEnd || off >= pages 8UL then salt ||| off else 0UL)
    let name = if role = 1UL then "RBTEL0V1" else "RBTEL0V2"
    write metadata textEnd
    write (metadata + 8UL) programBytes
    write (metadata + 16UL) (BitConverter.ToUInt64(Text.Encoding.ASCII.GetBytes name, 0))
    write (metadata + 24UL) (ArmUserImage.fingerprint pa)

/// Run on a machine with a live kernel root, a text blob, both linked images and `free` free pages.
let test name textPages freeRam free body =
    current <- name
    try
        HostMem.reset ()
        let boot, kernel, kernelL2, state = ramPages 1UL, ramPages 1UL, ramPages 1UL, ramPages 1UL
        fill garbage boot
        fill garbage state

        // Privileged kernel mappings: a table, a device block and two RAM blocks.
        let ramBlock = 0x0040000000000701UL
        let deviceBlock = 0x0060000000000405UL
        write kernelL2 ramBlock
        write (kernelL2 + 8UL) (0x200000UL ||| ramBlock)
        write kernel (kernelL2 ||| 3UL)
        write (kernel + 8UL) (0x40000000UL ||| deviceBlock)
        write (kernel + 8UL * 2UL) (0x80000000UL ||| ramBlock)
        write (kernel + 8UL * 511UL) (0x7FC0000000UL ||| ramBlock)

        let text = ramPages textPages
        for i in 0UL .. textPages * 512UL - 1UL do write (text + 8UL * i) (0xC0DE000000000001UL + i * 0x10001UL)

        let image = ramPages sourcePages
        sourceImage image 1UL 0x1210UL 0x4530UL
        sourceImage (image + serviceOffset) 2UL 0x2110UL 0x6A00UL

        // The last allocation, so that nothing is mapped after an Absent bank's bitmap page.
        let ram = ramPages (if freeRam = Absent then 1UL else free + 1UL)
        if freeRam = Dirty then
            for i in 0UL .. free do fill garbage (ram + pages i)
        stock state ram free

        write (boot + 0x100UL) kernel
        write (boot + 0x108UL) state
        write (boot + 0x900UL) image
        write (boot + 0x938UL) 0x4530UL
        write (boot + 0x940UL) 0x1210UL
        write (boot + 0xB38UL) 0UL // no completed reap
        write (boot + 0xB70UL) 0UL // no live allocation
        body { Boot = boot; Kernel = kernel; KernelL2 = kernelL2; State = state
               Ram = ram; RamEnd = ram + pages (free + 1UL); Free = free
               Text = text; TextPages = textPages; Image = image }
    with error -> failures.Add(sprintf "%s: threw %s" name (error.ToString()))

/// Run an action that must leave the kernel's tables, the shim and both sources alone.
let preserving m action =
    let originals =
        [ yield "kernel L1", m.Kernel
          yield "kernel L2", m.KernelL2
          for i in 0UL .. m.TextPages - 1UL do yield sprintf "text blob page %d" i, m.Text + pages i
          for i in 0UL .. sourcePages - 1UL do yield sprintf "source pair page %d" i, m.Image + pages i ]
        |> List.map (fun (what, page) -> what, page, words page)
    action ()
    for what, page, before in originals do sameWords (what + " unchanged") before (words page)

let build m = ArmUserSpace.tables m.Boot m.Text (m.Text + pages m.TextPages)

/// A failed build changes neither the boot info nor the allocator.
let fails m first stop =
    let boot, state = words m.Boot, words m.State
    equal "result" 0UL (ArmUserSpace.tables m.Boot first stop)
    sameWords "boot info after failure" boot (words m.Boot)
    sameWords "allocator state after failure" state (words m.State)

let rejects m first stop =
    preserving m (fun () ->
        fails m first stop
        equal "free pages after failure" m.Free (ArmPages.freePages m.State))

// ---- Successful builds ----

/// The page descriptor that a hardware walk from `root` reaches for `va`; 0UL if it stops earlier.
let walk root va =
    let rec visit level table =
        let entry = read (table + 8UL * uint64 (index level va))
        if entry &&& 3UL <> 3UL then 0UL
        elif level = 3 then entry
        else visit (level + 1) (entry &&& addressMask)
    visit 1 root

/// Walk one task's tables. Returns the task's VA to PA translation and every page backing the task.
let checkTask m tag =
    let what text = sprintf "task %d %s" tag text
    let field offset = read (m.Boot + offset + 8UL * (tag - 1UL))
    let ttbr = field 0x180UL
    let root = ttbr &&& addressMask
    equal (what "TTBR0") (root ||| (tag <<< 48)) ttbr

    let next level (table: uint64[]) va =
        let entry = table[index level va]
        equal (what (sprintf "L%d table descriptor" level)) 3UL (entry &&& tableMask)
        entry &&& addressMask

    let l1 = words root
    let l2Page = next 1 l1 textVa
    let expectedL1 = words m.Kernel
    expectedL1[index 1 textVa] <- l1[index 1 textVa]
    sameWords (what "L1") expectedL1 l1

    let l2 = words l2Page
    let l3Pages = [ textVa, next 2 l2 textVa; windowVa, next 2 l2 windowVa ]
    let expectedL2 = Array.zeroCreate<uint64> 512
    for va, _ in l3Pages do expectedL2[index 2 va] <- l2[index 2 va]
    sameWords (what "L2") expectedL2 l2

    let mapped = layout tag m.TextPages
    for va, bits in mapped do
        equal (what (sprintf "attributes at %x" va)) bits (walk root va &&& ~~~(addressMask ||| softwareMask))
    let used = mapped |> List.map fst |> set
    equal (what "addresses that should be unmapped") []
        [ for first, page in l3Pages do
            let l3 = words page
            for i in 0 .. 511 do
                let va = first + pages (uint64 i)
                if not (used.Contains va) && l3[i] <> 0UL then yield va ]
    for va in managedGuards do equal (what (sprintf "guard at %x" va)) 0UL (walk root va)

    let frame va = walk root va &&& addressMask
    for i in 0UL .. m.TextPages - 1UL do
        sameWords (what (sprintf "text page %d" i)) (words (m.Text + pages i)) (words (frame (textVa + pages i)))
    let expectedData = Array.zeroCreate<uint64> 512
    expectedData[0] <- tag
    sameWords (what "data page") expectedData (words (frame dataVa))
    for i in 0UL .. 3UL do
        sameWords (what (sprintf "stack page %d" i)) (Array.zeroCreate<uint64> 512) (words (frame (stackVa + pages i)))
    if tag = 1UL then
        sameWords (what "grant page") (Array.zeroCreate<uint64> 512) (words (frame grantVa))
        equal (what "reported grant PA") (frame grantVa) (read (m.Boot + 0x500UL))

    equal (what "reported data PA") (frame dataVa) (field 0x190UL)
    equal (what "reported text PA") (frame textVa) (field 0x1a0UL)

    let source = m.Image + (tag - 1UL) * serviceOffset
    let metadata = source + pages imagePages
    let evidence = m.Boot + 0xC00UL + 24UL * (tag - 1UL)
    equal (what "text end") (read metadata) (read evidence)
    equal (what "program bytes") (read (metadata + 8UL)) (read (evidence + 8UL))
    equal (what "mapped image fingerprint") (read (metadata + 24UL)) (read (evidence + 16UL))
    for i in 0UL .. imagePages - 1UL do
        sameWords (what (sprintf "managed image page %d" i))
            (words (source + pages i)) (words (frame (imageVa + pages i)))
    equal (what "window pages not zeroed") []
        [ for i in 0UL .. windowPages - 1UL do
            if words (frame (windowVa + pages i)) |> Array.exists (fun word -> word <> 0UL) then yield i ]
    for name, va, count, offset in
        [ "managed image", imageVa, imagePages, 0x908UL; "window", windowVa, windowPages, 0x918UL ] do
        let start = field offset
        equal (what (sprintf "%s pages not contiguous from the reported PA" name)) []
            [ for i in 0UL .. count - 1UL do if frame (va + pages i) <> start + pages i then yield i ]
    equal (what "window evidence before the hardware walk") 0UL (field 0x928UL)

    let locate va = frame va + (va &&& 0xFFFUL)
    locate, [ root; l2Page ] @ List.map snd l3Pages @ List.map (fst >> frame) mapped

/// Private writable words: the data page, and both ends of the managed data page, heap and stack.
let privateWords =
    [ dataVa + 8UL
      imageVa + pages 9UL; imageVa + pages 10UL - 8UL
      windowVa; windowVa + pages 256UL - 8UL
      windowVa + pages 256UL; windowVa + pages 512UL - 8UL ]

for textPages in [ 1UL; 3UL; 16UL ] do
    test (sprintf "%d text pages" textPages) textPages Dirty (needed textPages + 3UL) (fun m ->
        preserving m (fun () ->
            equal "result" 1UL (build m)
            equal "reported free pages" (ArmPages.freePages m.State) (read (m.Boot + 0x110UL))
            equal "grant desired, actual state" (1UL, 1UL) (read (m.Boot + 0x518UL), read (m.Boot + 0x520UL))
            equal "client source" m.Image (read (m.Boot + 0x900UL))
            equal "service source" (m.Image + serviceOffset) (read (m.Boot + 0x8F8UL))
            equal "client sizes preserved" (0x4530UL, 0x1210UL) (read (m.Boot + 0x938UL), read (m.Boot + 0x940UL))
            equal "unrelated boot info overwritten" []
                [ for offset in 0x948UL .. 8UL .. 0xFF8UL do
                    if (offset < 0xB38UL || offset > 0xB78UL)
                       && (offset < 0xC00UL || offset > 0xC28UL)
                       && read (m.Boot + offset) <> garbage then yield offset ]
            equal "no reap on launch" 0UL (read (m.Boot + 0xB38UL))
            equal "allocation size" (needed textPages) (read (m.Boot + 0xB60UL))
            equal "free before" m.Free (read (m.Boot + 0xB40UL))
            equal "free active" (m.Free - needed textPages) (read (m.Boot + 0xB48UL))
            let locate1, backing1 = checkTask m 1UL
            let locate2, backing2 = checkTask m 2UL
            let backing = backing1 @ backing2
            equal "pages used twice" [] (backing |> List.countBy id |> List.filter (fun (_, n) -> n > 1))
            equal "pages outside allocator RAM" []
                (backing |> List.filter (fun page -> page < m.Ram || page >= m.RamEnd))

            // Same VA, different memory.
            let tasks = [ 1UL, locate1; 2UL, locate2 ]
            for tag, locate in tasks do
                for va in privateWords do write (locate va) ((tag <<< 60) ||| va)
            for tag, locate in tasks do
                equal (sprintf "task %d tag" tag) tag (read (locate dataVa))
                for va in privateWords do
                    equal (sprintf "task %d word at %x" tag va) ((tag <<< 60) ||| va) (read (locate va))

            // The tasks own exactly the pages that were allocated.
            for page in List.distinct backing do
                equal (sprintf "page %x was allocated" page) true (ArmPages.releasePages m.State page 1UL)
            equal "free pages after releasing both tasks" m.Free (ArmPages.freePages m.State)))

// ---- Failures ----

for name, entry in
    [ "block", 0x0040004000000701UL
      "table", 0x0000000000200003UL ] do
    test (sprintf "user slot occupied by a %s" name) 1UL Absent (needed 1UL) (fun m ->
        write (m.Kernel + 8UL * uint64 (index 1 textVa)) entry
        rejects m m.Text (m.Text + pages 1UL))

// Offsets from the start of a 17-page blob, with RAM to spare.
for name, first, stop in
    [ "empty", 0UL, 0UL
      "reversed", pages 2UL, pages 1UL
      "unaligned start", 8UL, pages 2UL
      "unaligned end", 0UL, pages 1UL + 8UL
      "both ends unaligned", 8UL, pages 1UL + 8UL
      "17 pages", 0UL, pages 17UL ] do
    test (sprintf "bad text: %s" name) 17UL Absent (needed 17UL + 3UL) (fun m ->
        rejects m (m.Text + first) (m.Text + stop))

// Managed image addresses, some derived from the good one.
let limit = 0x8000000000UL
for name, change in
    [ "missing", (fun (_: uint64) -> 0UL)
      "off by a word", (fun image -> image + 8UL)
      "off by half a page", (fun image -> image + 0x800UL)
      "bit 39 set", (fun image -> image ||| limit)
      "bit 63 set", (fun image -> image ||| (1UL <<< 63))
      "at the limit", (fun _ -> limit)
      "missing service metadata page", (fun _ -> limit - pages (sourcePages - 1UL))
      "only client fits", (fun _ -> limit - serviceOffset)
      "last page crosses the limit", (fun _ -> limit - pages (imagePages - 1UL))
      "only the first page below the limit", (fun _ -> limit - pages 1UL)
      "end wraps to zero", (fun _ -> 0UL - pages imagePages)
      "end wraps past zero", (fun _ -> 0UL - pages 1UL) ] do
    test (sprintf "bad managed image: %s" name) 1UL Absent (needed 1UL + 3UL) (fun m ->
        write (m.Boot + 0x900UL) (change m.Image)
        rejects m m.Text (m.Text + pages 1UL))

// An invalid source in either role must not publish even the other task.
for role, baseOffset in [ "client", 0UL; "service", serviceOffset ] do
    for part, off in
        [ "code", 24UL; "writable data", pages 9UL; "role", pages imagePages + 16UL
          "fingerprint", pages imagePages + 24UL ] do
        test (sprintf "bad %s %s" role part) 1UL Absent (needed 1UL) (fun m ->
            let address = m.Image + baseOffset + off
            write address (read address ^^^ 1UL)
            rejects m m.Text (m.Text + pages m.TextPages))

// Keep the fingerprint and bootstrap lengths consistent to isolate the check
// of each individual entry, descriptor and padding byte.
for role, baseOffset, otherMarker in
    [ "client", 0UL, 0x3256304C45544252UL; "service", serviceOffset, 0x3156304C45544252UL ] do
    test (role + " layout admission") 1UL Absent (needed 1UL) (fun m ->
        let source = m.Image + baseOffset
        let meta = source + pages imagePages
        let textEnd, code = read meta, read (meta + 8UL)
        let split = imageVa + 16UL + code
        for name, addr, value in
            [ "entry in header", source + 8UL, imageVa + 12UL
              "program in runtime", source + 8UL, split
              "unaligned program", source + 8UL, imageVa + 17UL
              "unaligned runtime", source, split + 2UL
              "runtime in program", source, split - 4UL
              "runtime in padding", source, imageVa + textEnd
              "nonzero executable padding", source + textEnd, 0x8000000000000000UL
              "size wraps", meta + 8UL, UInt64.MaxValue - 3UL
              "overlaps constants", meta, pages 8UL + 4UL
              "misaligned end", meta, textEnd - 1UL
              "empty program", meta + 8UL, 0UL
              "empty runtime", meta, 16UL + code
              "wrong role", meta + 16UL, otherMarker ] do
            current <- role + ": " + name
            let old = read addr
            write addr value
            write (meta + 24UL) (ArmUserImage.fingerprint source)
            write (m.Boot + 0x938UL) (read (m.Image + pages imagePages))
            write (m.Boot + 0x940UL) (read (m.Image + pages imagePages + 8UL))
            rejects m m.Text (m.Text + pages m.TextPages)
            write addr old)

for slot in [ 0x938UL; 0x940UL ] do
    test (sprintf "stale startup length %x" slot) 1UL Absent (needed 1UL) (fun m ->
        write (m.Boot + slot) (read (m.Boot + slot) - 4UL)
        rejects m m.Text (m.Text + pages m.TextPages))

test "duplicate image with correct service marker" 1UL Absent (needed 1UL) (fun m ->
    let service = m.Image + serviceOffset
    for off in 0UL .. 8UL .. pages imagePages + 24UL do
        if off <> pages imagePages + 16UL then write (service + off) (read (m.Image + off))
    rejects m m.Text (m.Text + pages m.TextPages))

// Identical F# program text with distinct runtime, constants, or writable data must still be rejected
// even when both descriptors carry valid, distinct full-image fingerprints.
for part, diffOffset in
    [ "runtime", 16UL + 0x1210UL
      "constants", pages 8UL
      "writable data", pages 9UL ] do
    test (sprintf "duplicate program body with different %s" part) 1UL Absent (needed 1UL) (fun m ->
        let service = m.Image + serviceOffset
        let serviceMeta = service + pages imagePages
        for off in 0UL .. 8UL .. pages imagePages + 8UL do
            write (service + off) (read (m.Image + off))
        write (service + diffOffset) (read (service + diffOffset) ^^^ 1UL)
        let serviceFp = ArmUserImage.fingerprint service
        write (serviceMeta + 24UL) serviceFp
        equal "fingerprints differ" true (serviceFp <> read (m.Image + pages imagePages + 24UL))
        rejects m m.Text (m.Text + pages m.TextPages))

// Changing even the final 32-bit instruction of an otherwise identical program body is distinct.
test "same-size program bodies differing only in last instruction" 1UL Zeroed (needed 1UL) (fun m ->
    let service = m.Image + serviceOffset
    let serviceMeta = service + pages imagePages
    for off in 0UL .. 8UL .. pages imagePages + 8UL do
        write (service + off) (read (m.Image + off))
    let lastWord = 16UL + read (serviceMeta + 8UL) - 4UL
    let aligned = lastWord &&& ~~~7UL
    let shift = int ((lastWord &&& 7UL) * 8UL)
    write (service + aligned) (read (service + aligned) ^^^ (1UL <<< shift))
    write (serviceMeta + 24UL) (ArmUserImage.fingerprint service)
    equal "result" 1UL (build m)
    for tag in [ 1UL; 2UL ] do checkTask m tag |> ignore)

// Not rejected, so the build goes on to read the image, which has no memory behind it here.
test "managed pair ending at the limit" 1UL Zeroed (needed 1UL) (fun m ->
    write (m.Boot + 0x900UL) (limit - pages sourcePages)
    let faulted =
        try
            build m |> ignore
            false
        with HostFault _ -> true
    equal "image was read" true faulted)

// Every capacity that is too small, then exactly enough. One machine, restocked, serves all failures.
test "too few free pages" 2UL Absent 0UL (fun m ->
    preserving m (fun () ->
        for free in 0UL .. needed 2UL - 1UL do
            current <- sprintf "only %d free pages" free
            stock m.State m.Ram free
            fails m m.Text (m.Text + pages 2UL)))
test "exactly enough free pages" 2UL Zeroed (needed 2UL) (fun m ->
    equal "result" 1UL (build m)
    equal "free pages" 0UL (ArmPages.freePages m.State)
    equal "reported free pages" 0UL (read (m.Boot + 0x110UL)))

// ---- Page grant ----

// States: 1 client RW, 3 in transit (unmapped), 2 service RO, 0 retired (unmapped).

/// The client's and the service's leaf descriptors in a state.
let leaves grant state =
    match state with
    | 1UL -> grant ||| dataBits, 0UL
    | 2UL -> 0UL, grant ||| grantedBits
    | _ -> 0UL, 0UL

let tablesOf m tag =
    let next level table = read (table + 8UL * uint64 (index level grantVa)) &&& addressMask
    let l1 = read (m.Boot + 0x180UL + 8UL * (tag - 1UL)) &&& addressMask
    let l2 = next 1 l1
    [ l1; l2; next 2 l2 ]

let leafAt m tag = List.last (tablesOf m tag) + 8UL * uint64 (index 3 grantVa)

/// Request `desired`, step once, and compare every table, the boot page, the allocator state and the
/// data pages with what they held before. Only a result of 2 may change the actual state and the leaves.
let step m desired result next =
    let grant = read (m.Boot + 0x500UL)
    let from = read (m.Boot + 0x520UL)
    let what text = sprintf "step from %x to %x: %s" from desired text
    write (m.Boot + 0x518UL) desired
    let tables1, tables2 = tablesOf m 1UL, tablesOf m 2UL
    let watched =
        [ m.Boot; m.State; grant; read (m.Boot + 0x190UL); read (m.Boot + 0x198UL) ] @ tables1 @ tables2
    let expected = watched |> List.map (fun page -> page, words page)
    equal (what "result") result (ArmUserSpace.pageStep m.Boot)
    let client, service = leaves grant next
    let slot = index 3 grantVa
    for page, before in expected do
        let after = words page
        if result = 2UL then
            if page = m.Boot then before[0x520 / 8] <- next
            for l3, leaf in [ List.last tables1, client; List.last tables2, service ] do
                if page = l3 then
                    before[slot] <- leaf
                    if leaf <> 0UL then after[slot] <- after[slot] &&& ~~~softwareMask
        sameWords (what (sprintf "page %x" page)) before after

/// Build, let the client fill its page, run `body`, then check that the page still holds those bytes.
let granting name body =
    test ("page grant: " + name) 1UL Zeroed (needed 1UL) (fun m ->
        preserving m (fun () ->
            equal "result" 1UL (build m)
            let grant = read (m.Boot + 0x500UL)
            let pattern = Array.init 512 (fun i -> uint64 (i + 1) * 0x9E3779B97F4A7C15UL)
            let clientPage = read (leafAt m 1UL) &&& addressMask
            pattern |> Array.iteri (fun i value -> write (clientPage + 8UL * uint64 i) value)
            body m grant pattern
            sameWords "client's bytes at the original PA" pattern (words grant)))

// Desired state, result, actual state afterwards.
for name, path in
    [ "each state in turn",
        [ 1UL, 1UL, 1UL; 3UL, 2UL, 3UL; 3UL, 1UL, 3UL; 2UL, 2UL, 2UL; 2UL, 1UL, 2UL; 0UL, 2UL, 0UL; 0UL, 1UL, 0UL ]
      "straight to the service", [ 2UL, 2UL, 3UL; 2UL, 2UL, 2UL; 2UL, 1UL, 2UL; 0UL, 2UL, 0UL ]
      "retired by the client", [ 0UL, 2UL, 0UL; 0UL, 1UL, 0UL ]
      "retired in transit", [ 2UL, 2UL, 3UL; 0UL, 2UL, 0UL; 0UL, 1UL, 0UL ] ] do
    granting name (fun m _ pattern ->
        for desired, result, next in path do
            step m desired result next
            if next = 2UL then
                sameWords "client's bytes read through the service" pattern (words (read (leafAt m 2UL) &&& addressMask))
        for desired in [ 1UL; 2UL; 3UL ] do step m desired 0UL 0UL)

// In each state: the steps that reach it and the states that may be requested from it.
for state, path, allowed in
    [ 1UL, [], [ 0UL; 1UL; 2UL; 3UL ]
      3UL, [ 3UL ], [ 0UL; 2UL; 3UL ]
      2UL, [ 3UL; 2UL ], [ 0UL; 2UL ]
      0UL, [ 0UL ], [ 0UL ] ] do
    let high = 1UL <<< 32    // must not be truncated away
    granting (sprintf "rejections in state %d" state) (fun m grant _ ->
        for next in path do step m next 2UL next
        for desired in [ 0UL; 1UL; 2UL; 3UL; 4UL; high ||| state; UInt64.MaxValue ] do
            if not (List.contains desired allowed) then step m desired 0UL state

        // Actual state that is not a state, or that the tables contradict.
        for actual in [ 0UL; 1UL; 2UL; 3UL; 4UL; high ||| state; UInt64.MaxValue ] do
            if actual > 3UL || leaves grant actual <> leaves grant state then
                write (m.Boot + 0x520UL) actual
                for desired in List.distinct [ actual; state; 0UL ] do step m desired 0UL actual
        write (m.Boot + 0x520UL) state

        // One wrong leaf, for a repeated request and for retirement.
        let other = read (m.Boot + 0x190UL)
        let client, service = leaves grant state
        for tag, correct in [ 1UL, client; 2UL, service ] do
            let at = leafAt m tag
            let original = read at
            for wrong in
                [ yield! [ 0UL; grant ||| dataBits; grant ||| grantedBits; other ||| dataBits; other ||| grantedBits ]
                  if correct <> 0UL then yield! [ correct ^^^ pxn; correct ^^^ uxn; correct ^^^ (1UL <<< 11) ] ] do
                if wrong <> correct then
                    write at wrong
                    for desired in List.distinct [ state; 0UL ] do step m desired 0UL state
            write at original

        // The rejections left a usable grant behind.
        step m state 1UL state)

// ---- Paired exit, physical reclamation and restart ----

let releaseRejected m reason =
    let boot, state, bitmap = words m.Boot, words m.State, words m.Ram
    equal reason 0UL (ArmUserSpace.release m.Boot)
    sameWords (reason + " boot") boot (words m.Boot)
    sameWords (reason + " allocator") state (words m.State)
    sameWords (reason + " bitmap") bitmap (words m.Ram)

test "reap requires both roots offline and no outstanding grant" 1UL Zeroed (2UL * needed 1UL) (fun m ->
    equal "launch" 1UL (build m)
    // Enough capacity to leak the live pair if launch does not check its lifetime.
    fails m m.Text (m.Text + pages m.TextPages)
    let grant = read (m.Boot + 0x500UL)
    let reap = m.Boot + 0xB38UL
    write reap 1UL
    releaseRejected m "client still owns the grant"
    step m 3UL 2UL 3UL
    releaseRejected m "grant queued"
    step m 2UL 2UL 2UL
    releaseRejected m "service still owns the grant"
    step m 0UL 2UL 0UL
    for marker in [ 0UL; 2UL; (1UL <<< 32) + 1UL ] do
        write reap marker
        releaseRejected m "missing or invalid reap"
    write reap 1UL
    let client, service = tablesOf m 1UL, tablesOf m 2UL
    let first, second = List.head client, List.head service
    for slot, bad in
        [ m.Boot + 0x180UL, second ||| (1UL <<< 48)
          m.Boot + 0x188UL, first ||| (2UL <<< 48)
          m.Boot + 0x180UL, first ||| (2UL <<< 48)
          m.Boot + 0x100UL, 0x3000UL
          m.Boot + 0x108UL, 0x3000UL
          m.Boot + 0xB58UL, second
          m.Boot + 0xB60UL, needed 1UL - 2UL
          m.Boot + 0x918UL, read (m.Boot + 0x920UL)
          m.Boot + 0x500UL, grant + pages 1UL
          m.Boot + 0x518UL, 2UL
          first + 8UL * uint64 (index 1 textVa), service[1] ||| 3UL
          service[1], client[2] ||| 3UL
          first, 0UL
          leafAt m 1UL, grant ||| dataBits
          leafAt m 2UL, grant ||| grantedBits ] do
        let old = read slot
        write slot bad
        releaseRejected m (sprintf "inconsistent release at %x" slot)
        write slot old
    // The allocation bitmap, not the roots alone, governs what may be scrubbed.
    let hole = read (m.Boot + 0x920UL) + pages 42UL
    write hole garbage
    equal "create hole" true (ArmPages.releasePages m.State hole 1UL)
    releaseRejected m "partially returned extent"
    equal "no premature scrub" garbage (read hole)
    equal "restore extent" hole (ArmPages.allocPages m.State 1UL)
    equal "clean reap still usable" 1UL (ArmUserSpace.release m.Boot))

test "dirty managed pair restarts in the same physical pages" 3UL Zeroed (needed 3UL + 1UL) (fun m ->
    preserving m (fun () ->
        let neighbor = ArmPages.allocPages m.State 1UL
        fill garbage neighbor
        equal "first launch" 1UL (build m)
        let first = read (m.Boot + 0xB58UL)
        let count = needed m.TextPages
        equal "extent matches client root" first (List.head (tablesOf m 1UL))
        let grant = read (m.Boot + 0x500UL)
        fill garbage grant
        for tag in [ 1UL; 2UL ] do
            let root = List.head (tablesOf m tag)
            for va, bits in layout tag m.TextPages do
                if bits = dataBits then fill (garbage + tag) (walk root va &&& addressMask)
        step m 2UL 2UL 3UL
        step m 2UL 2UL 2UL
        step m 0UL 2UL 0UL
        write (m.Boot + 0xB38UL) 1UL
        equal "release" 1UL (ArmUserSpace.release m.Boot)
        equal "reclaimed entire pair" count (ArmPages.freePages m.State)
        equal "free after" count (read (m.Boot + 0xB50UL))
        equal "scrubbed pages" count (read (m.Boot + 0xB68UL))
        equal "still-held neighbor" true (words neighbor |> Array.forall ((=) garbage))
        equal "lifetime references cleared" (0UL, 0UL, 0UL)
            (read (m.Boot + 0xB38UL), read (m.Boot + 0xB70UL), read (m.Boot + 0xB78UL))
        equal "scheduler and generation state preserved" []
            [ for off in 0xB00UL .. 8UL .. 0xB30UL do if read (m.Boot + off) <> garbage then yield off ]
        equal "mapping references retained after release" []
            [ for start in [ 0x180UL; 0x500UL; 0x908UL ] do
                for off in 0UL .. 8UL .. 40UL do if read (m.Boot + start + off) <> 0UL then yield start + off ]
        equal "uncleared physical pages" []
            [ for i in 0UL .. count - 1UL do
                if words (first + pages i) |> Array.exists ((<>) 0UL) then yield i ]
        releaseRejected m "double release"
        write (m.Boot + 0xB38UL) 1UL
        releaseRejected m "replayed reap"
        write (m.Boot + 0xB38UL) 0UL
        equal "second launch" 1UL (build m)
        equal "same physical extent" first (read (m.Boot + 0xB58UL))
        equal "new grant state" (1UL, 1UL) (read (m.Boot + 0x518UL), read (m.Boot + 0x520UL))
        equal "old hardware evidence cleared" 0UL (read (m.Boot + 0x528UL))
        for tag in [ 1UL; 2UL ] do checkTask m tag |> ignore
        step m 0UL 2UL 0UL
        write (m.Boot + 0xB38UL) 1UL
        equal "second release" 1UL (ArmUserSpace.release m.Boot)
        equal "no free-page drift" count (ArmPages.freePages m.State)))

test "shorter replacement service on reused pages" 1UL Zeroed (needed 1UL) (fun m ->
    equal "first launch" 1UL (build m)
    let oldCopy = read (m.Boot + 0x910UL)
    let oldFingerprint = read (m.Boot + 0xC28UL)
    equal "old service code in replacement padding" true (read (oldCopy + 0x5800UL) <> 0UL)
    step m 0UL 2UL 0UL
    write (m.Boot + 0xB38UL) 1UL
    equal "release" 1UL (ArmUserSpace.release m.Boot)
    sourceImage (m.Image + serviceOffset) 2UL 0x1010UL 0x3200UL
    preserving m (fun () ->
        equal "replacement launch" 1UL (build m)
        equal "reused service physical pages" oldCopy (read (m.Boot + 0x910UL))
        equal "service evidence refreshed" true (read (m.Boot + 0xC28UL) <> oldFingerprint)
        for tag in [ 1UL; 2UL ] do checkTask m tag |> ignore))

// ---- Result ----

if failures.Count > 0 then
    for failure in Seq.truncate 40 failures do eprintfn "FAIL: %s" failure
    eprintfn "%d failures in %d checks" failures.Count checks
    exit 1
printfn "arm64 userspace: %d checks passed" checks
