// AArch64 platform discovery (os/arch/arm64/platform.fs): the FDT parser, run on a
// real QEMU device tree and on generated v17 trees, valid and malformed.
//   dotnet fsi scripts/test_arm64_platform.fsx VIRT.dtb RAM_MIB CPUS [gicv3 [EXPECTED_FIXTURE_TOKEN | initrd START_HEX END_HEX]]
// The first three are required. QEMU writes the tree and exits without booting:
//   qemu-system-aarch64 -M virt,dumpdtb=VIRT.dtb -cpu cortex-a72 -m 1024 -smp 4
// which is then checked with: VIRT.dtb 1024 4
// For a tree from -M virt,gic-version=3,dumpdtb=VIRT.dtb add gicv3, which also
// checks the GIC, timer and virtio values. Without it the tree must have no GICv3.
// EXPECTED_FIXTURE_TOKEN (16 hex digits, not all zero) also checks the tree's
// rbt.blk_fixture bootarg, for a tree dumped with -append rbt.blk_fixture=TOKEN.
// initrd START_HEX END_HEX (end exclusive) is for a tree captured from a real Linux
// boot with an initrd, and checks that range. Otherwise the tree must have no initrd.
// The parser reads through Addr on the host layer's simulated memory (HostMem).
#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs" "../os/arch/arm64/platform.fs"

open System
open System.IO
open HostLayer

// ---- Queries ----

type Query = { Label: string; Run: uint64 -> uint64 -> uint64 }
let uartBase = { Label = "uartBase"; Run = fun dtb bound -> ArmPlatform.uartBase dtb bound }
let uartSize = { Label = "uartSize"; Run = fun dtb bound -> ArmPlatform.uartSize dtb bound }
let ramBase = { Label = "ramBase"; Run = fun dtb bound -> ArmPlatform.ramBase dtb bound }
let ramSize = { Label = "ramSize"; Run = fun dtb bound -> ArmPlatform.ramSize dtb bound }
let cpuCount = { Label = "cpuCount"; Run = fun dtb bound -> ArmPlatform.cpuCount dtb bound }

let query label run = { Label = label; Run = run }
let indexed label run (index: uint64) =
    { Label = sprintf "%s(%d)" label index; Run = fun dtb bound -> run dtb bound index }
let dtbSize = query "dtbSize" ArmPlatform.dtbSize
let ramCount = query "ramCount" ArmPlatform.ramCount
let ramBaseAt = indexed "ramBaseAt" ArmPlatform.ramBaseAt
let ramSizeAt = indexed "ramSizeAt" ArmPlatform.ramSizeAt
let reservationCount = query "reservationCount" ArmPlatform.reservationCount
let reservationBase = indexed "reservationBase" ArmPlatform.reservationBase
let reservationSize = indexed "reservationSize" ArmPlatform.reservationSize
let initrdBase = query "initrdBase" ArmPlatform.initrdBase
let initrdSize = query "initrdSize" ArmPlatform.initrdSize
let cpuMpidr = indexed "cpuMpidr" ArmPlatform.cpuMpidr
let psciMethod = query "psciMethod" ArmPlatform.psciMethod
let gicDistBase = query "gicDistBase" ArmPlatform.gicDistBase
let gicDistSize = query "gicDistSize" ArmPlatform.gicDistSize
let gicRedistBase = query "gicRedistBase" ArmPlatform.gicRedistBase
let gicRedistSize = query "gicRedistSize" ArmPlatform.gicRedistSize
let timerIrq = query "timerIrq" ArmPlatform.timerIrq
let timerVirtIrq = query "timerVirtIrq" ArmPlatform.timerVirtIrq
let virtioCount = query "virtioCount" ArmPlatform.virtioCount
let virtioBase = indexed "virtioBase" ArmPlatform.virtioBase
let virtioSize = indexed "virtioSize" ArmPlatform.virtioSize
let virtioIrq = indexed "virtioIrq" ArmPlatform.virtioIrq

let mutable reads = 0
/// Map the blob, without copying, as the only memory of an empty machine; returns
/// its page-aligned address. Any access but a byte read inside the blob faults,
/// including the byte just past its end.
let map (data: byte[]) =
    HostMem.reset ()
    let window =
        { new IIoWindow with
            member _.Read(off, width) =
                reads <- reads + 1
                if width <> 1 || off >= int64 data.Length then
                    raise (HostFault(sprintf "%d-byte read at %d of a %d-byte blob" width off data.Length))
                int64 data.[int off]
            member _.Write(off, _, _) = raise (HostFault(sprintf "write to the blob at %d" off)) }
    let size = int64 (max 1 data.Length)
    uint64 (HostMem.mmioMap (HostMem.addWindow size window) size)

let mutable checks = 0
let failures = ResizeArray<string>()
let expectAt name (expected: (Query * uint64) list) dtb bound =
    for query, value in expected do
        checks <- checks + 1
        try
            let actual = query.Run dtb bound
            if actual <> value then
                failures.Add(sprintf "%s: %s expected 0x%x, got 0x%x" name query.Label value actual)
        with error -> failures.Add(sprintf "%s: %s threw %s" name query.Label (error.ToString()))
let expect name expected (data: byte[]) = expectAt name expected (map data) (uint64 data.Length)

let uart (start, size) = [ uartBase, start; uartSize, size ]
let ram (start, size) = [ ramBase, start; ramSize, size ]
let cpus count = [ cpuCount, count ]
let noUart, noRam = uart (0UL, 0UL), ram (0UL, 0UL)

let invalid = UInt64.MaxValue
/// The count and every range, then 0 for the index just past the end and the largest one.
let extents count baseAt sizeAt (ranges: (uint64 * uint64) list) =
    let entry index (start, size) = [ baseAt index, start; sizeAt index, size ]
    [ yield count, uint64 ranges.Length
      yield! ranges |> List.mapi (fun i range -> entry (uint64 i) range) |> List.concat
      yield! entry (uint64 ranges.Length) (0UL, 0UL)
      yield! entry UInt64.MaxValue (0UL, 0UL) ]
let rams = extents ramCount ramBaseAt ramSizeAt
let reservations = extents reservationCount reservationBase reservationSize
let initrd (start, size) = [ initrdBase, start; initrdSize, size ]
let mpidrs values = values @ [ invalid ] |> List.mapi (fun i value -> cpuMpidr (uint64 i), value)
let psci conduit = [ psciMethod, conduit ]
let gic (dist, distSize) (redist, redistSize) =
    [ gicDistBase, dist; gicDistSize, distSize; gicRedistBase, redist; gicRedistSize, redistSize ]
let timers (physical, virt) = [ timerIrq, physical; timerVirtIrq, virt ]
let virtios devices =
    extents virtioCount virtioBase virtioSize (devices |> List.map (fun (start, size, _) -> start, size))
    @ ((devices |> List.map (fun (_, _, irq) -> irq)) @ [ 0UL ]
       |> List.mapi (fun i irq -> virtioIrq (uint64 i), irq))
let noGic, noTimers = gic (0UL, 0UL) (0UL, 0UL), timers (0UL, 0UL)
let nothing =
    noUart @ noRam @ cpus 0UL @ [ dtbSize, 0UL ] @ rams []
    @ [ reservationCount, invalid; reservationBase 0UL, 0UL; reservationSize 0UL, 0UL ]
    @ initrd (0UL, invalid) @ mpidrs [] @ psci 0UL @ noGic @ noTimers @ virtios []

// ---- Tree builder ----

type Node = { Name: string; Props: (string * byte[]) list; Kids: Node list }
/// Raw is one arbitrary structure word, for streams the other cases cannot express.
type Token = Begin of string | Prop of string * byte[] | End | Nop | Finish | Raw of uint32

let be32 (v: uint32) = [| byte (v >>> 24); byte (v >>> 16); byte (v >>> 8); byte v |]
let be64 (v: uint64) = Array.append (be32 (uint32 (v >>> 32))) (be32 (uint32 v))
let ascii (s: string) = Text.Encoding.ASCII.GetBytes s
let str s = ascii (s + "\000")
let strs items = items |> List.map str |> Array.concat
/// A number in count cells. Cells above 64 bits hold 1, so the value cannot be represented.
let cells count value =
    let wide = Array.append (Array.concat (List.replicate (max 0 (count - 2)) (be32 1u))) (be64 value)
    Array.skip (wide.Length - 4 * count) wide

let node name props kids = { Name = name; Props = props; Kids = kids }
let rec emit tree =
    [ yield Begin tree.Name
      yield! List.map Prop tree.Props
      yield! List.collect emit tree.Kids
      yield End ]

/// Layout: 40-byte header, terminated reservation map, structure block, strings block.
let assembleWith (reserved: (uint64 * uint64) list) tokens =
    let names = tokens |> List.choose (function Prop(name, _) -> Some name | _ -> None) |> List.distinct
    let offsets = names |> List.scan (fun at name -> at + name.Length + 1) 0
    let nameOffset = Map.ofSeq (Seq.zip names offsets)
    let pad (bytes: byte[]) = Array.append bytes (Array.zeroCreate ((4 - bytes.Length % 4) % 4))
    let encode token =
        match token with
        | Begin name -> Array.append (be32 1u) (pad (str name))
        | End -> be32 2u
        | Prop(name, value) ->
            Array.concat [ be32 3u; be32 (uint32 value.Length); be32 (uint32 nameOffset.[name]); pad value ]
        | Nop -> be32 4u
        | Finish -> be32 9u
        | Raw word -> be32 word
    let structure = tokens |> List.map encode |> Array.concat
    let strings = strs names
    let reserveMap =
        reserved @ [ 0UL, 0UL ] |> List.collect (fun (start, size) -> [ be64 start; be64 size ]) |> Array.concat
    let structAt = 40 + reserveMap.Length
    let stringsAt = structAt + structure.Length
    let header =
        [ 0xd00dfeedu; uint32 (stringsAt + strings.Length); uint32 structAt; uint32 stringsAt; 40u
          17u; 16u; 0u; uint32 strings.Length; uint32 structure.Length ]
    Array.concat [ header |> List.map be32 |> Array.concat; reserveMap; structure; strings ]
let assemble tokens = assembleWith [] tokens
let build tree = assemble (emit tree @ [ Finish ])

// Header fields, by word index.
let magic, totalSize, structOffset, stringsOffset, reserveOffset = 0, 1, 2, 3, 4
let lastCompatible, stringsSize, structSize = 6, 8, 9
let field index (data: byte[]) =
    Array.fold (fun value b -> (value <<< 8) ||| uint32 b) 0u data.[4 * index .. 4 * index + 3]
let patch index value (data: byte[]) =
    let copy = Array.copy data
    Array.blit (be32 value) 0 copy (4 * index) 4
    copy

// ---- Boards and edits ----

let reg a s (start, size) = "reg", Array.append (cells a start) (cells s size)
let widths a s = [ "#address-cells", be32 (uint32 a); "#size-cells", be32 (uint32 s) ]
let serial a s compatible (start: uint64, size) =
    node (sprintf "pl011@%x" start) [ "compatible", strs compatible; reg a s (start, size) ] []
let pl011 = [ "arm,pl011"; "arm,primecell" ]

/// /cpus with one CPU per status (None leaves the property out), plus a
/// cpu-map, which is a child of /cpus but not a CPU.
let cpuNodes a statuses =
    let cpu index status =
        node (sprintf "cpu@%x" index)
            [ yield "device_type", str "cpu"
              yield "compatible", str "arm,cortex-a72"
              yield "reg", cells a (uint64 index)
              match status with Some text -> yield "status", str text | None -> () ] []
    let map = node "cpu-map" [] [ node "cluster0" [] [ node "core0" [ "cpu", be32 1u ] [] ] ]
    node "cpus" (widths a 0) (map :: List.mapi cpu statuses)

let board a s (ramRange: uint64 * uint64) uartRange =
    let console = serial a s pl011 uartRange
    let path = str ("/" + console.Name)
    node "" (widths a s @ [ "compatible", str "test,board" ])
        [ node "chosen" [ "stdout-path", path ] []
          node "aliases" [ "serial0", path ] []
          node (sprintf "memory@%x" (fst ramRange)) [ "device_type", str "memory"; reg a s ramRange ] []
          cpuNodes (a |> max 1 |> min 2) [ None; Some "okay" ]
          console ]

let editKid name change tree =
    if tree.Kids |> List.exists (fun kid -> kid.Name = name) |> not then failwithf "fixture has no %s" name
    { tree with Kids = tree.Kids |> List.map (fun kid -> if kid.Name = name then change kid else kid) }
let drop key tree = { tree with Props = tree.Props |> List.filter (fun (name, _) -> name <> key) }
let set key value tree = { drop key tree with Props = (drop key tree).Props @ [ key, value ] }
let add kid tree = { tree with Kids = tree.Kids @ [ kid ] }
let without name tree = { tree with Kids = tree.Kids |> List.filter (fun kid -> kid.Name <> name) }
let choose path = editKid "chosen" (set "stdout-path" (str path))
let rename key other tree =
    { tree with Props = tree.Props |> List.map (fun (name, value) -> (if name = key then other else name), value) }

let words values = values |> List.map be32 |> Array.concat
let regs a s ranges = ranges |> List.map (fun range -> snd (reg a s range)) |> Array.concat
let gicPhandle = 0x8002u
let timerCells = [ 1u; 13u; 4u; 1u; 14u; 4u; 1u; 11u; 4u; 1u; 10u; 4u ]

/// A board with every device the queries know, at addresses unlike QEMU's and
/// offset by origin. virtio@1 and the "unused" reservation are disabled.
let deviceBoard a s (origin: uint64) =
    let at (offset: uint64) (size: uint64) = origin + offset, size
    let virtio index range spi status =
        node (sprintf "virtio@%d" index)
            ([ "compatible", str "virtio,mmio"; reg a s range; "interrupts", words [ 0u; spi; 1u ] ] @ status) []
    let disabled = [ "status", str "disabled" ]
    let devices =
        [ node "gic"
            [ "compatible", str "arm,gic-v3"
              "#interrupt-cells", be32 3u
              "interrupt-controller", [||]
              "phandle", be32 gicPhandle
              "reg", regs a s [ at 0x2F000000UL 0x10000UL; at 0x2F100000UL 0x200000UL ] ] []
          node "timer"
            [ "compatible", strs [ "arm,armv8-timer"; "arm,armv7-timer" ]; "interrupts", words timerCells ] []
          node "psci"
            [ "compatible", strs [ "arm,psci-1.0"; "arm,psci-0.2"; "arm,psci" ]; "method", str "smc" ] []
          virtio 0 (at 0x1C130000UL 0x200UL) 42u []
          virtio 1 (at 0x1C138000UL 0x200UL) 43u disabled
          virtio 2 (at 0x1C140000UL 0x1000UL) 987u [ "status", str "okay" ]
          node "reserved-memory" (widths a s @ [ "ranges", [||] ])
            [ node "firmware" [ "reg", regs a s [ at 0x90000000UL 0x10000UL; at 0x90100000UL 0x1000UL ]; "no-map", [||] ] []
              node "unused" ([ reg a s (at 0x98000000UL 0x1000UL) ] @ disabled) []
              node "log" [ reg a s (at 0xA0000000UL 0x2000UL) ] [] ] ]
    let bare = board a s (at 0x80000000UL 0x40000000UL) (at 0x1C090000UL 0x1000UL)
    { bare with Kids = bare.Kids @ devices }
    |> set "interrupt-parent" (be32 gicPhandle)
    |> editKid "chosen" (fun chosen ->
        chosen
        |> set "linux,initrd-start" (cells a (origin + 0x88000000UL))
        |> set "linux,initrd-end" (cells a (origin + 0x88123456UL)))

let boardReserved origin =
    [ origin + 0x90000000UL, 0x10000UL; origin + 0x90100000UL, 0x1000UL; origin + 0xA0000000UL, 0x2000UL ]
let boardGic origin = gic (origin + 0x2F000000UL, 0x10000UL) (origin + 0x2F100000UL, 0x200000UL)
let boardVirtio origin = [ origin + 0x1C130000UL, 0x200UL, 74UL; origin + 0x1C140000UL, 0x1000UL, 1019UL ]
let boardFound origin =
    uart (origin + 0x1C090000UL, 0x1000UL) @ cpus 2UL @ mpidrs [ 0UL; 1UL ]
    @ rams [ origin + 0x80000000UL, 0x40000000UL ] @ reservations (boardReserved origin)
    @ initrd (origin + 0x88000000UL, 0x123456UL) @ psci 2UL @ boardGic origin @ timers (30UL, 27UL)
    @ virtios (boardVirtio origin)

// ---- The real QEMU virt tree ----

/// Zero is refused because blkFixture returns it for a missing token.
let isFixtureToken (text: string) =
    text.Length = 16 && Seq.forall Uri.IsHexDigit text && Convert.ToUInt64(text, 16) <> 0UL
/// A hex address, with or without 0x.
let (|Hex|_|) (text: string) =
    let digits = if text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then text.Substring 2 else text
    match UInt64.TryParse(digits, Globalization.NumberStyles.AllowHexSpecifier, Globalization.CultureInfo.InvariantCulture) with
    | true, value -> Some value
    | _ -> None
let dtbPath, ramMiB, cpuTotal, gicv3, expectedFixture, expectedInitrd =
    let noInitrd = 0UL, 0UL
    match fsi.CommandLineArgs with
    | [| _; path; mib; count |] -> path, UInt64.Parse mib, UInt64.Parse count, false, None, noInitrd
    | [| _; path; mib; count; "gicv3" |] -> path, UInt64.Parse mib, UInt64.Parse count, true, None, noInitrd
    | [| _; path; mib; count; "gicv3"; token |] when isFixtureToken token ->
        path, UInt64.Parse mib, UInt64.Parse count, true, Some(Convert.ToUInt64(token, 16)), noInitrd
    | [| _; path; mib; count; "gicv3"; "initrd"; Hex first; Hex last |] when last > first ->
        path, UInt64.Parse mib, UInt64.Parse count, true, None, (first, last - first)
    | _ ->
        failwith "usage: dotnet fsi scripts/test_arm64_platform.fsx VIRT.dtb RAM_MIB CPUS [gicv3 [EXPECTED_FIXTURE_TOKEN | initrd START_HEX END_HEX]] (token: 16 hex digits, nonzero; END_HEX: exclusive, above START_HEX)"
let qemu = File.ReadAllBytes dtbPath
expect "QEMU virt"
    (uart (0x9000000UL, 0x1000UL) @ ram (0x40000000UL, ramMiB * 1024UL * 1024UL) @ cpus cpuTotal) qemu
expect "QEMU virt, half the file" nothing (Array.truncate (qemu.Length / 2) qemu)
expect "QEMU virt platform"
    ([ dtbSize, uint64 (field totalSize qemu) ] @ rams [ 0x40000000UL, ramMiB * 1024UL * 1024UL ]
     @ reservations [] @ initrd expectedInitrd @ mpidrs (List.init (int cpuTotal) uint64) @ psci 1UL) qemu
if gicv3 then
    let transports = List.init 32 (fun i -> 0xa000000UL + 0x200UL * uint64 i, 0x200UL, 48UL + uint64 i)
    expect "QEMU virt GICv3"
        (gic (0x8000000UL, 0x10000UL) (0x80a0000UL, 0xf60000UL) @ timers (30UL, 27UL) @ virtios transports) qemu
else expect "QEMU virt without GICv3" noGic qemu

// ---- Valid trees ----

let ramRange, uartRange = (0x140000000UL, 0x200000000UL), (0x909000000UL, 0x1000UL)
let found = uart uartRange @ ram ramRange @ cpus 2UL
let tree = board 2 2 ramRange uartRange
let console = "pl011@909000000"
let memory = "memory@140000000"
let good = build tree
expect "2/2 cells above 4 GiB" found good

let lowRam, lowUart = (0x40000000UL, 0x8000000UL), (0x9000000UL, 0x1000UL)
expect "1/1 cells" (uart lowUart @ ram lowRam @ cpus 2UL) (build (board 1 1 lowRam lowUart))
expect "2/1 cells" (uart uartRange @ ram (0x140000000UL, 0x8000000UL) @ cpus 2UL)
    (build (board 2 1 (0x140000000UL, 0x8000000UL) uartRange))

expect "root children reversed" found (build { tree with Kids = List.rev tree.Kids })
expect "NOP before every token" found (assemble (emit tree @ [ Finish ] |> List.collect (fun t -> [ Nop; t ])))
let junk = Array.create 64 0xA5uy
expect "bytes past totalsize" found (Array.append good junk)
expect "slack inside totalsize" found
    (Array.append good junk |> patch totalSize (uint32 (good.Length + junk.Length)))

// Only the root's own chosen, memory, cpus and UART count, wherever the bus node sits.
let soc =
    node "soc" (widths 2 2 @ [ "compatible", str "simple-bus"; "ranges", [||] ])
        [ node "chosen" [ "stdout-path", str "/soc/pl011@9200000" ] []
          node "memory@0" [ "device_type", str "memory"; reg 2 2 (0x1000UL, 0x1000UL) ] []
          cpuNodes 2 [ None ]
          serial 2 2 pl011 (0x9200000UL, 0x1000UL) ]
expect "nested decoys last" found (build (add soc tree))
expect "nested decoys first" found (build { tree with Kids = soc :: tree.Kids })

// ---- Block fixture bootarg ----

let blkFixture = { Label = "blkFixture"; Run = fun dtb bound -> ArmPlatform.blkFixture dtb bound }
match expectedFixture with
| Some token -> expect "QEMU virt block fixture" [ blkFixture, token ] qemu
| None -> ()
let withArgs value =editKid "chosen" (set "bootargs" value) tree
let fixtureArg = "rbt.blk_fixture=0123456789abCDEF"
let fixtureToken = 0x0123456789ABCDEFUL
for name, args in
    [ "alone", fixtureArg
      "between other arguments", "console=ttyAMA0 " + fixtureArg + " quiet"
      "other whitespace", "\t quiet\n" + fixtureArg + "\r\n"
      "after a long line", String('a', 3000) + " " + fixtureArg
      "before the separator", fixtureArg + " -- init"
      "dashes that are no separator", "--x --- " + fixtureArg
      "beside similar keys",
          "xrbt.blk_fixture=1 rbt.blk_fixture2=1 rbt.blk_fixtur=1 RBT.BLK_FIXTURE=1 " + fixtureArg ] do
    expect ("bootargs " + name) ((blkFixture, fixtureToken) :: found) (build (withArgs (str args)))
expect "bootargs token with every bit set" [ blkFixture, UInt64.MaxValue ]
    (build (withArgs (str "rbt.blk_fixture=ffffFFFFffffFFFF")))

for name, value in
    [ "empty property", [||]
      "empty string", str ""
      "key absent", str "console=ttyAMA0 quiet"
      "key inside a word", str ("x" + fixtureArg)
      "key inside a value", str ("x=" + fixtureArg)
      "key in another case", str "RBT.blk_fixture=0123456789abcdef"
      "longer key", str "rbt.blk_fixture2=0123456789abcdef"
      "no value", str "rbt.blk_fixture"
      "empty value", str "rbt.blk_fixture="
      "15 digits", str "rbt.blk_fixture=0123456789abcde"
      "17 digits", str (fixtureArg + "0")
      "0x and 16 digits", str "rbt.blk_fixture=0x0123456789abcdef"
      "0x and 14 digits", str "rbt.blk_fixture=0x0123456789abcd"
      "bad digit", str "rbt.blk_fixture=0123456789abcdeg"
      "byte before '0'", str "rbt.blk_fixture=0123456789abcde/"
      "space after =", str "rbt.blk_fixture= 0123456789abcdef"
      "trailing comma", str (fixtureArg + ",")
      "zero", str "rbt.blk_fixture=0000000000000000"
      "same key twice", str (fixtureArg + " " + fixtureArg)
      "malformed duplicate last", str (fixtureArg + " rbt.blk_fixture=1")
      "malformed duplicate first", str ("rbt.blk_fixture=1 " + fixtureArg)
      "zero duplicate first", str ("rbt.blk_fixture=0000000000000000 " + fixtureArg)
      "bare duplicate", str (fixtureArg + " rbt.blk_fixture")
      "after the separator", str ("quiet -- " + fixtureArg)
      "duplicate after the separator", str (fixtureArg + " -- " + fixtureArg)
      "quoted token", str ("\"" + fixtureArg + "\"")
      "quoted value", str "rbt.blk_fixture=\"0123456789abcdef\""
      "inside a quoted value", str ("x=\"a " + fixtureArg + " b\"")
      "open quote after it", str (fixtureArg + " x=\"a")
      "single quote", str ("x='a " + fixtureArg + " b'")
      "backslash", str ("x=a\\ " + fixtureArg)
      "no NUL", ascii fixtureArg
      "embedded NUL after it", strs [ fixtureArg; "quiet" ]
      "embedded NUL before it", strs [ "quiet"; fixtureArg ]
      "second NUL", str (fixtureArg + "\000") ] do
    expect ("bootargs " + name) ((blkFixture, 0UL) :: found) (build (withArgs value))

expect "no bootargs" [ blkFixture, 0UL ] good
expect "bootargs without /chosen" [ blkFixture, 0UL ] (build (without "chosen" tree))
expect "bootargs on the root only" [ blkFixture, 0UL ] (build (set "bootargs" (str fixtureArg) tree))
expect "bootargs in a nested chosen" [ blkFixture, 0UL ]
    (build (add (node "soc" [] [ node "chosen" [ "bootargs", str fixtureArg ] [] ]) tree))
// Ambiguous trees: a valid token must not count, whichever duplicate holds it.
let validArgs, otherArgs = ("bootargs", str fixtureArg), ("bootargs", str "quiet")
for name, first, second in
    [ "identical", [ validArgs ], [ validArgs ]
      "token first", [ validArgs ], [ otherArgs ]
      "token last", [ otherArgs ], [ validArgs ] ] do
    let withProps props = editKid "chosen" (fun kid -> { kid with Props = kid.Props @ props }) tree
    expect ("duplicate bootargs, " + name) ((blkFixture, 0UL) :: found) (build (withProps (first @ second)))
    expect ("duplicate /chosen, " + name) ((blkFixture, 0UL) :: found)
        (build (add (node "chosen" second []) (withProps first)))
expect "duplicate /chosen, second empty" ((blkFixture, 0UL) :: found)
    (build (add (node "chosen" [] []) (withArgs (str fixtureArg))))
expect "duplicate /chosen, first without bootargs" ((blkFixture, 0UL) :: found)
    (build (add (node "chosen" [ validArgs ] []) tree))
let fixtureBlob = build (withArgs (str fixtureArg))
expect "bootargs in a truncated blob" [ blkFixture, 0UL ] (Array.truncate (fixtureBlob.Length - 1) fixtureBlob)
expectAt "bootargs with a null pointer" [ blkFixture, 0UL ] 0UL (uint64 fixtureBlob.Length)

// ---- UART selection ----

let other = 0x909100000UL, 0x2000UL
let two = add (serial 2 2 pl011 other) tree
let withConsole change = editKid console change tree
for name, range, fixture in
    [ "second PL011 chosen", other, choose "/pl011@909100000" two
      "path with options", uartRange, choose ("/" + console + ":115200n8") tree
      "alias", uartRange, choose "serial0" tree
      "alias with options", uartRange, choose "serial0:115200n8" tree
      "alias to second PL011", other,
          two |> editKid "aliases" (set "serial1" (str "/pl011@909100000")) |> choose "serial1:9600"
      "status okay", uartRange, withConsole (set "status" (str "okay"))
      "PL011 not first in compatible", uartRange,
          withConsole (set "compatible" (strs [ "vendor,uart"; "arm,pl011"; "arm,primecell" ])) ] do
    expect name (uart range @ ram ramRange @ cpus 2UL) (build fixture)

// Every tree here still holds an enabled PL011 unless its own node is the
// defect. The parser must return 0 rather than fall back to one not chosen.
let ns16550 = serial 2 2 [ "ns16550a" ] other
for name, fixture in
    [ "chosen is not a PL011", add ns16550 tree |> choose "/pl011@909100000"
      "chosen PL011 disabled", two |> editKid console (set "status" (str "disabled"))
      "chosen PL011 failed", two |> editKid console (set "status" (str "fail"))
      "no chosen node", without "chosen" tree
      "no stdout-path", editKid "chosen" (drop "stdout-path") tree
      "path to no node", choose "/pl011@1" tree
      "path is a prefix of the node", choose "/pl011@90900000" tree
      "path extends the node", choose ("/" + console + "0") tree
      "unknown alias", choose "serial1" tree
      "alias prefix", choose "serial" tree
      "alias to no node", editKid "aliases" (set "serial0" (str "/pl011@1")) tree |> choose "serial0"
      "PL011 behind a child bus", add soc tree |> choose "/soc/pl011@9200000"
      "compatible extends arm,pl011", withConsole (set "compatible" (str "arm,pl011-axi"))
      "compatible ends in arm,pl011", withConsole (set "compatible" (str "xarm,pl011"))
      "compatible is a prefix", withConsole (set "compatible" (str "arm,pl01"))
      "only primecell", withConsole (set "compatible" (str "arm,primecell"))
      "no compatible", withConsole (drop "compatible") ] do
    expect name (noUart @ ram ramRange @ cpus 2UL) (build fixture)

// ---- CPUs ----

for name, statuses, count in
    [ "one CPU", [ None ], 1UL
      "disabled CPU between enabled ones", [ None; Some "disabled"; Some "okay" ], 2UL
      "every CPU disabled", [ Some "disabled"; Some "disabled" ], 0UL ] do
    expect name (uart uartRange @ ram ramRange @ cpus count)
        (build (editKid "cpus" (fun _ -> cpuNodes 2 statuses) tree))
expect "no /cpus" (cpus 0UL) (build (without "cpus" tree))

// ---- Malformed values: only the queries that need the value must fail ----

let wrapping = 0xFFFFFFFFFFFFF000UL, 0x2000UL
expect "no memory node" noRam (build (without memory tree))
for name, value in
    [ "reg wraps", snd (reg 2 2 wrapping)
      "reg empty", [||]
      "reg missing a size cell", Array.truncate 12 (snd (reg 2 2 lowRam))
      "reg with a partial second entry", Array.append (snd (reg 2 2 lowRam)) (be32 0u) ] do
    expect ("memory " + name) noRam (build (editKid memory (set "reg" value) tree))
    expect ("PL011 " + name) noUart (build (withConsole (set "reg" value)))
expect "memory without reg" noRam (build (editKid memory (drop "reg") tree))
expect "PL011 without reg" noUart (build (withConsole (drop "reg")))

for a, s in [ 3, 2; 2, 3; 0, 2; 2, 0 ] do
    expect (sprintf "unsupported %d/%d cells" a s) (noUart @ noRam) (build (board a s ramRange uartRange))
for key in [ "#address-cells"; "#size-cells" ] do
    expect (key + " is two bytes") (noUart @ noRam) (build (set key [| 0uy; 2uy |] tree))

expect "stdout-path without NUL" noUart
    (build (editKid "chosen" (set "stdout-path" (ascii ("/" + console))) tree))
expect "compatible without NUL" noUart (build (withConsole (set "compatible" (ascii "arm,pl011"))))

// ---- Devices ----

let origin = 0x900000000UL
let devices = deviceBoard 2 2 origin
let deviceBlob = build devices
let allFound = boardFound origin
expect "devices, 2/2 cells above 4 GiB" ((dtbSize, uint64 deviceBlob.Length) :: allFound) deviceBlob
expect "devices, 1/1 cells" (boardFound 0UL) (build (deviceBoard 1 1 0UL))
expect "devices, NOP before every token" allFound
    (assemble (emit devices @ [ Finish ] |> List.collect (fun t -> [ Nop; t ])))
expect "dtbSize excludes trailing bytes" [ dtbSize, uint64 good.Length ] (Array.append good junk)
expect "dtbSize includes slack" [ dtbSize, uint64 (good.Length + junk.Length) ]
    (Array.append good junk |> patch totalSize (uint32 (good.Length + junk.Length)))
expect "no devices"
    (reservations [] @ initrd (0UL, 0UL) @ psci 0UL @ noGic @ noTimers @ virtios []) good

// Nested devices do not count, nor does a GIC that is not the interrupt parent.
let decoys = (deviceBoard 2 2 0xA00000000UL).Kids
let otherGic = decoys |> List.find (fun kid -> kid.Name = "gic") |> set "phandle" (be32 0x9000u)
expect "device decoys first" allFound
    (build { devices with Kids = node "soc" (widths 2 2 @ [ "ranges", [||] ]) decoys
                                 :: { otherGic with Name = "gic-other" } :: devices.Kids })

// Names at the parser's limits (node 255 bytes, property 63), and just past them.
let longNames nodeLength propLength =
    build (add (node (String('n', nodeLength)) [ String('p', propLength), str "x" ] []) devices)
expect "longest names" allFound (longNames 255 63)
expect "node name too long" nothing (longNames 256 63)
expect "property name too long" nothing (longNames 255 64)

/// Apply each change to one root child and check the same expectation.
let eachChange kid expected changes =
    for name, change in changes do
        expect (sprintf "%s: %s" kid name) expected (build (editKid kid change devices))
let disable = set "status" (str "disabled")

// RAM: every nonempty tuple of every enabled node, in tree order.
let high = 0x1000000000UL, 0x40000000UL
let bank name range = node name [ "device_type", str "memory"; reg 2 2 range ] []
let banks =
    tree
    |> editKid memory (set "reg" (regs 2 2 [ ramRange; 0x5000UL, 0UL; lowRam ]))
    |> add (bank "memory@off" (0x2000000000UL, 0x1000UL) |> disable)
    |> add (bank "memory@high" high)
expect "several RAM extents" (rams [ ramRange; lowRam; high ]) (build banks)
expect "bad later RAM node" (rams []) (build (add (bank "memory@bad" wrapping) banks))

// CPUs. Indices count enabled CPUs only.
expect "MPIDR skips a disabled CPU" (mpidrs [ 0UL; 2UL ])
    (build (editKid "cpus" (fun _ -> cpuNodes 2 [ None; Some "disabled"; Some "okay" ]) tree))
let secondCpu change = build (editKid "cpus" (editKid "cpu@1" change) tree)
for mpidr in [ 0x0100000203UL; 0xFF00FFFFFFUL ] do
    expect "64-bit MPIDR" (mpidrs [ 0UL; mpidr ]) (secondCpu (set "reg" (be64 mpidr)))
for name, change in
    [ "bit 24", set "reg" (be64 0x1000000UL)
      "bit 31", set "reg" (be64 0x80000000UL)
      "bit 40", set "reg" (be64 0x10000000000UL)
      "one cell of two", set "reg" (be32 1u)
      "empty", set "reg" [||]
      "missing", drop "reg" ] do
    expect ("MPIDR reg: " + name) [ cpuMpidr 1UL, invalid ] (secondCpu change)
eachChange "cpus" [ cpuMpidr 0UL, invalid; cpuMpidr 1UL, invalid ]
    [ "three address cells", set "#address-cells" (be32 3u)
      "no address cells", set "#address-cells" (be32 0u)
      "one size cell", set "#size-cells" (be32 1u)
      "size cells missing", drop "#size-cells" ]

// Reservations: the header map comes first, then /reserved-memory.
let headerMap = [ 0x980000000UL, 0x1000UL; 0x9BFFFF000UL, 0x1000UL ]
expect "header reservations" (reservations headerMap) (assembleWith headerMap (emit tree @ [ Finish ]))
expect "both kinds of reservation" (reservations (headerMap @ boardReserved origin))
    (assembleWith headerMap (emit devices @ [ Finish ]))
expect "header reservation wraps" nothing (assembleWith [ wrapping ] (emit devices @ [ Finish ]))
let withLog change = editKid "log" change
eachChange "reserved-memory" [ reservationCount, invalid ]
    [ "no ranges", drop "ranges"
      "translated ranges", set "ranges" (Array.concat [ be64 0UL; be64 0x1000UL; be64 0x1000UL ])
      "address cells differ from root", set "#address-cells" (be32 1u)
      "size cells differ from root", set "#size-cells" (be32 1u)
      "cells missing", drop "#address-cells"
      "dynamic", add (node "pool" [ "size", be64 0x100000UL; "alignment", be64 0x1000UL ] [])
      "reg wraps", withLog (set "reg" (regs 2 2 [ wrapping ]))
      "reg partial", withLog (set "reg" (be64 0x1000UL))
      "reg empty", withLog (set "reg" [||]) ]
/// Append an identical copy of a property, so the repetition is the only defect.
let repeat key tree = { tree with Props = tree.Props @ (tree.Props |> List.filter (fun (name, _) -> name = key)) }
eachChange "reserved-memory" [ reservationCount, invalid ]
    [ "status unknown", withLog (set "status" (str "fail"))
      "status empty", withLog (set "status" [||])
      "status okay without NUL", withLog (set "status" (ascii "okay"))
      "status disabled without NUL", withLog (set "status" (ascii "disabled"))
      "status with a second string", withLog (set "status" (strs [ "disabled"; "okay" ]))
      "duplicate reg", withLog (repeat "reg")
      "duplicate reg, disabled", editKid "unused" (repeat "reg")
      "duplicate status okay", withLog (set "status" (str "okay") >> repeat "status")
      "duplicate status disabled", editKid "unused" (repeat "status") ]

// Initrd.
let first, last = "linux,initrd-start", "linux,initrd-end"
let limits a b = set first a >> set last b
eachChange "chosen" (initrd (0x48000000UL, 0x1000UL))
    [ "32-bit initrd", limits (be32 0x48000000u) (be32 0x48001000u) ]
eachChange "chosen" (initrd (0UL, 0UL))
    [ "no initrd", drop first >> drop last
      "similar initrd names", rename first "linux,initrd-starT" >> rename last "linux,initrd-end2" ]
eachChange "chosen" (initrd (0UL, invalid))
    [ "initrd start only", drop last
      "initrd end only", drop first
      "initrd ends before its start", limits (be64 0x948001000UL) (be64 0x948000000UL)
      "initrd widths differ", limits (be32 0x48000000u) (be64 0x48001000UL)
      "initrd start empty", set first [||]
      "initrd values of three cells", limits (cells 3 0x48000000UL) (cells 3 0x48001000UL) ]
eachChange "chosen" [ initrdSize, invalid ]
    [ "duplicate initrd start", repeat first
      "duplicate initrd end", repeat last
      "initrd start equals end", limits (be64 0x948000000UL) (be64 0x948000000UL) ]
expect "initrd with a duplicate /chosen last" [ initrdSize, invalid ] (build (add (node "chosen" [] []) devices))
expect "initrd with a duplicate /chosen first" [ initrdSize, invalid ]
    (build { devices with Kids = node "chosen" [] [] :: devices.Kids })

// PSCI.
eachChange "psci" (psci 1UL) [ "hvc", set "method" (str "hvc") ]
eachChange "psci" (psci 2UL) [ "0.2 only", set "compatible" (str "arm,psci-0.2") ]
eachChange "psci" (psci 0UL)
    [ "disabled", disable
      "0.1 only", set "compatible" (str "arm,psci")
      "method missing", drop "method"
      "method unknown", set "method" (str "svc")
      "method prefix", set "method" (str "hv")
      "method without NUL", set "method" (ascii "hvc") ]

// GIC.
let windows dist redist = set "reg" (regs 2 2 [ dist; redist ])
let dist, redist = (0x92F000000UL, 0x10000UL), (0x92F100000UL, 0x200000UL)
eachChange "gic" noGic
    [ "disabled", disable
      "GICv2", set "compatible" (str "arm,cortex-a15-gic")
      "compatible extends arm,gic-v3", set "compatible" (str "arm,gic-v3-its")
      "not a controller", rename "interrupt-controller" "interrupt-controlleR"
      "four interrupt cells", set "#interrupt-cells" (be32 4u)
      "interrupt cells missing", drop "#interrupt-cells"
      "phandle missing", drop "phandle"
      "phandle differs", set "phandle" (be32 (gicPhandle + 1u))
      "phandle is two bytes", set "phandle" [| 0x80uy; 2uy |]
      "no redistributor", set "reg" (regs 2 2 [ dist ])
      "partial redistributor", set "reg" (Array.truncate 28 (regs 2 2 [ dist; redist ]))
      "misaligned distributor", windows (0x92F001000UL, 0x10000UL) redist
      "misaligned redistributor", windows dist (0x92F101000UL, 0x200000UL)
      "empty distributor", windows (fst dist, 0UL) redist
      "empty redistributor", windows dist (fst redist, 0UL)
      "redistributor wraps", windows dist (0xFFFFFFFFFFFF0000UL, 0x20000UL) ]
expect "no interrupt-parent" noGic (build (drop "interrupt-parent" devices))
expect "interrupt-parent to no node" noGic (build (set "interrupt-parent" (be32 0x7777u) devices))

// Timer.
let otherParent = set "interrupt-parent" (be32 0x7777u)
eachChange "timer" noTimers
    [ "disabled", disable
      "ARMv7 only", set "compatible" (str "arm,armv7-timer")
      "other interrupt parent", otherParent
      "interrupts missing", drop "interrupts"
      "interrupts truncated", set "interrupts" (Array.truncate 46 (words timerCells))
      "SPIs", set "interrupts" (words (timerCells |> List.mapi (fun i cell -> if i % 3 = 0 then 0u else cell)))
      "PPIs out of range", set "interrupts" (words (timerCells |> List.mapi (fun i cell -> if i % 3 = 1 then 16u else cell))) ]

// virtio-mmio. Only one enabled transport is left, so a defect must leave none.
let lastVirtio = without "virtio@0" devices
expect "one virtio" (virtios (List.tail (boardVirtio origin))) (build lastVirtio)
for name, change in
    [ "disabled", disable
      "compatible extends virtio,mmio", set "compatible" (str "virtio,mmio2")
      "other interrupt parent", otherParent
      "interrupts missing", drop "interrupts"
      "interrupts truncated", set "interrupts" (words [ 0u; 42u ])
      "PPI", set "interrupts" (words [ 1u; 10u; 1u ])
      "SPI out of range", set "interrupts" (words [ 0u; 988u; 1u ])
      "SPI wraps", set "interrupts" (words [ 0u; 0xFFFFFFF0u; 1u ])
      "reg missing", drop "reg"
      "reg partial", set "reg" (be64 0x91C140000UL)
      "reg empty window", set "reg" (regs 2 2 [ 0x91C140000UL, 0UL ])
      "reg wraps", set "reg" (regs 2 2 [ wrapping ]) ] do
    expect ("virtio: " + name) (virtios []) (build (editKid "virtio@2" change lastVirtio))

// The small tree below is cut at every byte; sample this larger one.
for length in 0 .. 16 .. deviceBlob.Length - 1 do
    expect (sprintf "devices truncated to %d bytes" length) nothing (Array.truncate length deviceBlob)
    expect (sprintf "devices totalsize %d" length) nothing (patch totalSize (uint32 length) deviceBlob)

// An explicit redistributor stride is unsupported, even one equal to the
// architectural size. Only the GIC windows fail; interrupt routing does not use it.
let strideOrigin = 0x100000000UL
let strideBoard = deviceBoard 2 2 strideOrigin
let strideOthers = timers (30UL, 27UL) @ virtios (boardVirtio strideOrigin)
expect "GIC without redistributor-stride" (boardGic strideOrigin @ strideOthers) (build strideBoard)
for name, value in
    [ "128 KiB", be64 0x20000UL
      "256 KiB", be64 0x40000UL
      "one cell", be32 0x20000u
      "zero", be64 0UL
      "empty", [||] ] do
    expect ("GIC redistributor-stride " + name) (noGic @ strideOthers)
        (build (editKid "gic" (set "redistributor-stride" value) strideBoard))

// ---- Bad arguments: every query must fail without reading memory ----

// A read of the mapped tree is counted; a read anywhere else faults.
let goodAt = map good
for name, dtb, bound in
    [ "null pointer", 0UL, uint64 good.Length
      "null pointer, largest bound", 0UL, UInt64.MaxValue
      "dtb + bound wraps to zero", goodAt, UInt64.MaxValue - goodAt + 1UL
      "dtb + largest bound wraps", goodAt, UInt64.MaxValue
      "header wraps the address space", 0xFFFFFFFFFFFFFFF8UL, 40UL ] do
    reads <- 0
    expectAt name nothing dtb bound
    checks <- checks + 1
    if reads <> 0 then failures.Add(sprintf "%s: %d memory reads" name reads)

// ---- Malformed structure: every query must fail ----

for length in 0 .. good.Length - 1 do
    expect (sprintf "truncated to %d bytes" length) nothing (Array.truncate length good)
    // The missing bytes are still in memory here, so an unchecked read would succeed.
    expect (sprintf "totalsize %d" length) nothing (patch totalSize (uint32 length) good)

let headerWord index change = patch index (change (field index good)) good
for name, data in
    [ "bad magic", headerWord magic (fun v -> v ^^^ 1u)
      "little-endian magic", patch magic 0xedfe0dd0u good
      "incompatible version", patch lastCompatible 18u good
      "totalsize past the bound", headerWord totalSize ((+) 1u)
      "structure offset at totalsize", patch structOffset (uint32 good.Length) good
      "structure offset wraps", patch structOffset 0xFFFFFFF8u good
      "structure offset misaligned", headerWord structOffset ((+) 1u)
      "structure size zero", patch structSize 0u good
      "structure size cuts off FDT_END", headerWord structSize (fun v -> v - 4u)
      "structure size runs into strings", headerWord structSize ((+) 4u)
      "structure size huge", patch structSize 0xFFFFFFFCu good
      "strings offset past totalsize", patch stringsOffset (uint32 good.Length + 4u) good
      "strings offset wraps", patch stringsOffset 0xFFFFFFF8u good
      "strings size zero", patch stringsSize 0u good
      "strings size cuts off the last NUL", headerWord stringsSize (fun v -> v - 1u)
      "strings size past totalsize", headerWord stringsSize ((+) 1u)
      "strings size huge", patch stringsSize 0xFFFFFFFFu good
      "reservation map past totalsize", patch reserveOffset (uint32 good.Length + 8u) good ] do
    expect name nothing data

let body = emit tree                                   // ends with the root's End
let unclosed = List.truncate (body.Length - 1) body
/// Tokens spliced in among the root's properties.
let inRoot extra = List.head body :: extra @ List.tail body @ [ Finish ]
for name, tokens in
    [ "name offset at the strings end", inRoot [ Raw 3u; Raw 4u; Raw (field stringsSize good); Raw 0u ]
      "name offset huge", inRoot [ Raw 3u; Raw 4u; Raw 0xFFFFFFFFu; Raw 0u ]
      "property length past the structure", inRoot [ Raw 3u; Raw (field structSize good); Raw 0u ]
      "property length wraps", inRoot [ Raw 3u; Raw 0xFFFFFFFFu; Raw 0u ]
      "unknown token", inRoot [ Raw 5u ]
      "FDT_END inside the root", inRoot [ Finish ]
      "property header cut off", unclosed @ [ Raw 3u; Raw 4u ]
      "node name without NUL", unclosed @ [ Raw 1u; Raw 0x61616161u ]
      "no FDT_END", body
      "root not closed", unclosed @ [ Finish ]
      "extra FDT_END_NODE", body @ [ End; Finish ]
      "property before the root", Prop("model", str "x") :: body @ [ Finish ]
      "property after the root", body @ [ Prop("model", str "x"); Finish ]
      "second root", body @ emit (node "" [] []) @ [ Finish ]
      "word after FDT_END", body @ [ Finish; Raw 0xA5A5A5A5u ]
      "second FDT_END", body @ [ Finish; Finish ]
      "empty structure", [ Finish ] ] do
    expect name nothing (assemble tokens)

// ---- Result ----

if failures.Count > 0 then
    for failure in Seq.truncate 40 failures do eprintfn "FAIL: %s" failure
    eprintfn "%d of %d checks failed" failures.Count checks
    exit 1
printfn "arm64 platform: %d checks passed" checks
