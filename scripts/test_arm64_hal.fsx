// ARM64 HAL, MMU Granule (4K/16K, >40-bit PA), Recursive FDT `ranges`, Console/IrqChip Traits,
// TTBR1/TTBR0 Split + ASID + TPIDR_EL0 + TLBI ASIDE1IS, and PCIe ECAM / BAR Sizing host test suite.
//   dotnet fsi scripts/test_arm64_hal.fsx
#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs" "../os/mem.fs" "../os/ipc_scalar.fs" "../os/page_scalar.fs" "../lib/driver/Device.fs" "../lib/protocols/VirtioGpuWire.fs" "../drivers/virtio/SplitRing.fs" "../os/arm64/abi.fs" "../os/arm64/platform.fs" "../os/arm64/FdtRanges.fs" "../os/arm64/mmu_granule.fs" "../os/arm64/hal.fs" "../os/arm64/pages.fs" "../os/arm64/user_layout.fs" "../os/arm64/user_image.fs" "../os/arm64/userspace.fs" "../os/arm64/endpoint.fs" "../os/arm64/grant.fs" "../os/arm64/simple_fb.fs" "../os/arm64/apple_soc.fs" "../os/arm64/interrupt.fs" "../os/arm64/virt.fs" "../os/arm64/virtio.fs" "../os/arm64/pcie.fs" "../os/arm64/io.fs" "../os/arm64/desktop.fs"

open System
open System.Buffers.Binary
open System.Collections.Generic
open System.Text
open HostLayer

let mutable checks = 0
let failures = ResizeArray<string>()
let mutable suite = ""

let equal label (expected: 'a) (actual: 'a) =
    checks <- checks + 1
    if expected <> actual then
        failures.Add(sprintf "[%s] %s: expected %A, got %A" suite label expected actual)

let check label cond = equal label true cond

// ---- Minimal FDT v17 builder for multi-SoC & multi-level `ranges` tests --------

type FdtProp = string * byte[]
type FdtNode = { Name: string; Props: FdtProp list; Children: FdtNode list }

let be32Bytes (values: uint32 list) : byte[] =
    let buf = Array.zeroCreate<byte> (values.Length * 4)
    values |> List.iteri (fun i v -> BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(i * 4, 4), v))
    buf

let strBytes (s: string) : byte[] = Array.append (Encoding.ASCII.GetBytes s) [| 0uy |]
let strListBytes (ss: string list) : byte[] = ss |> List.map strBytes |> Array.concat

let buildFdt (root: FdtNode) : byte[] =
    let structBuf = ResizeArray<byte>()
    let strBuf = ResizeArray<byte>()
    let strOffsets = Dictionary<string, uint32>()

    let addStr (s: string) =
        match strOffsets.TryGetValue s with
        | true, off -> off
        | false, _ ->
            let off = uint32 strBuf.Count
            strOffsets.[s] <- off
            strBuf.AddRange(Encoding.ASCII.GetBytes s)
            strBuf.Add 0uy
            off

    let emitU32 (v: uint32) =
        let tmp = Array.zeroCreate<byte> 4
        BinaryPrimitives.WriteUInt32BigEndian(tmp, v)
        structBuf.AddRange tmp

    let pad4 () =
        while structBuf.Count % 4 <> 0 do structBuf.Add 0uy

    let rec emitNode (n: FdtNode) =
        emitU32 1u
        structBuf.AddRange(Encoding.ASCII.GetBytes n.Name)
        structBuf.Add 0uy
        pad4 ()
        for pname, pval in n.Props do
            let nameOff = addStr pname
            emitU32 3u
            emitU32 (uint32 pval.Length)
            emitU32 nameOff
            structBuf.AddRange pval
            pad4 ()
        for c in n.Children do emitNode c
        emitU32 2u

    emitNode root
    emitU32 9u

    let headerSize = 40
    let rsvOff = 40
    let rsvSize = 16 // terminator only
    let structOff = rsvOff + rsvSize
    let structSize = structBuf.Count
    let strOff = structOff + structSize
    let strSize = strBuf.Count
    let totalSize = strOff + strSize
    let blob = Array.zeroCreate<byte> totalSize
    let w32 (off: int) (v: uint32) = BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(off, 4), v)
    w32 0 0xD00DFEEDu
    w32 4 (uint32 totalSize)
    w32 8 (uint32 structOff)
    w32 12 (uint32 strOff)
    w32 16 (uint32 rsvOff)
    w32 20 17u
    w32 24 16u
    w32 28 0u
    w32 32 (uint32 strSize)
    w32 36 (uint32 structSize)
    structBuf.CopyTo(blob, structOff)
    strBuf.CopyTo(blob, strOff)
    blob

let loadBlobToHostMem (blob: byte[]) : uint64 =
    let aligned = ((int64 blob.Length + 4095L) / 4096L) * 4096L
    let pa = HostMem.allocPhys aligned
    let kva = HostMem.physToKva pa
    for i in 0 .. blob.Length - 1 do
        HostMem.write (kva + int64 i) 1 (int64 blob.[i])
    uint64 kva

// ================================================================================
// 1. PARAMETERIZED PAGE GRANULE (4K & 16K), TCR_EL1, >40-BIT PA, 3-/4-LEVEL WALK
// ================================================================================

suite <- "MMU Granule 4K/16K"

equal "4K pageShift" 12UL (ArmMmuGranule.pageShift ArmMmuGranule.Granule4K)
equal "16K pageShift" 14UL (ArmMmuGranule.pageShift ArmMmuGranule.Granule16K)
equal "4K pageSize" 4096UL (ArmMmuGranule.pageSize ArmMmuGranule.Granule4K)
equal "16K pageSize" 16384UL (ArmMmuGranule.pageSize ArmMmuGranule.Granule16K)
equal "4K levelBits" 9UL (ArmMmuGranule.levelBits ArmMmuGranule.Granule4K)
equal "16K levelBits" 11UL (ArmMmuGranule.levelBits ArmMmuGranule.Granule16K)
equal "4K entriesPerTable" 512UL (ArmMmuGranule.entriesPerTable ArmMmuGranule.Granule4K)
equal "16K entriesPerTable" 2048UL (ArmMmuGranule.entriesPerTable ArmMmuGranule.Granule16K)
equal "4K blockSizeL2" 0x200000UL (ArmMmuGranule.blockSizeL2 ArmMmuGranule.Granule4K)
equal "16K blockSizeL2" 0x2000000UL (ArmMmuGranule.blockSizeL2 ArmMmuGranule.Granule16K)
equal "4K TG0" 0b00UL (ArmMmuGranule.tcrTg0 ArmMmuGranule.Granule4K)
equal "16K TG0" 0b10UL (ArmMmuGranule.tcrTg0 ArmMmuGranule.Granule16K)
equal "4K TG1" 0b10UL (ArmMmuGranule.tcrTg1 ArmMmuGranule.Granule4K)
equal "16K TG1" 0b01UL (ArmMmuGranule.tcrTg1 ArmMmuGranule.Granule16K)

// Level shifts and start levels
equal "4K L0 shift" 39UL (ArmMmuGranule.levelShift ArmMmuGranule.Granule4K 0UL)
equal "4K L1 shift" 30UL (ArmMmuGranule.levelShift ArmMmuGranule.Granule4K 1UL)
equal "4K L2 shift" 21UL (ArmMmuGranule.levelShift ArmMmuGranule.Granule4K 2UL)
equal "4K L3 shift" 12UL (ArmMmuGranule.levelShift ArmMmuGranule.Granule4K 3UL)
equal "16K L0 shift" 47UL (ArmMmuGranule.levelShift ArmMmuGranule.Granule16K 0UL)
equal "16K L1 shift" 36UL (ArmMmuGranule.levelShift ArmMmuGranule.Granule16K 1UL)
equal "16K L2 shift" 25UL (ArmMmuGranule.levelShift ArmMmuGranule.Granule16K 2UL)
equal "16K L3 shift" 14UL (ArmMmuGranule.levelShift ArmMmuGranule.Granule16K 3UL)
equal "16K L0 entries" 2UL (ArmMmuGranule.levelEntriesId ArmMmuGranule.Granule16KId 0UL)
equal "16K L1 entries" 2048UL (ArmMmuGranule.levelEntriesId ArmMmuGranule.Granule16KId 1UL)

equal "4K 39-bit startLevel (3-level)" 1UL (ArmMmuGranule.startLevel ArmMmuGranule.Granule4K 39UL)
equal "4K 48-bit startLevel (4-level)" 0UL (ArmMmuGranule.startLevel ArmMmuGranule.Granule4K 48UL)
equal "16K 36-bit startLevel (3-level)" 1UL (ArmMmuGranule.startLevel ArmMmuGranule.Granule16K 36UL)
equal "16K 47-bit startLevel (4-level)" 0UL (ArmMmuGranule.startLevel ArmMmuGranule.Granule16K 47UL)
equal "16K 48-bit startLevel (4-level)" 0UL (ArmMmuGranule.startLevel ArmMmuGranule.Granule16K 48UL)

// >40-bit PA (IPS encodings)
for paBits, ips, expectedLimit in
    [ 32UL, ArmMmuGranule.Ips32Bit, 0x100000000UL
      36UL, ArmMmuGranule.Ips36Bit, 0x1000000000UL
      40UL, ArmMmuGranule.Ips40Bit, 0x10000000000UL
      42UL, ArmMmuGranule.Ips42Bit, 0x40000000000UL
      44UL, ArmMmuGranule.Ips44Bit, 0x100000000000UL
      48UL, ArmMmuGranule.Ips48Bit, 0x1000000000000UL ] do
    equal (sprintf "encodeIps %d" paBits) ips (ArmMmuGranule.encodeIps paBits)
    equal (sprintf "paBitsForIps %d" ips) paBits (ArmMmuGranule.paBitsForIps ips)
    equal (sprintf "paLimitForIps %d" ips) expectedLimit (ArmMmuGranule.paLimitForIps ips)
equal "invalid IPS" 0UL (ArmMmuGranule.paBitsForIps 6UL)

// TCR_EL1 encoding matches hardware values!
let tcr4k39Split = ArmMmuGranule.encodeTcr ArmMmuGranule.Granule4K 39UL 39UL ArmMmuGranule.Ips40Bit false false false
equal "4K 39-bit TTBR0+TTBR1 TCR_EL1 matches memory.S" 0x2B5193519UL tcr4k39Split
let tcr4k39NoTtbr1 = ArmMmuGranule.encodeTcr ArmMmuGranule.Granule4K 39UL 39UL ArmMmuGranule.Ips40Bit false true false
equal "4K 39-bit EPD1=1 TCR_EL1" 0x280993519UL tcr4k39NoTtbr1

let tcr16k47Apple = ArmMmuGranule.encodeTcr ArmMmuGranule.Granule16K 47UL 47UL ArmMmuGranule.Ips42Bit false false true
equal "16K Apple M1 T0SZ=17" 17UL (tcr16k47Apple &&& 0x3FUL)
equal "16K Apple M1 TG0=0b10" 2UL ((tcr16k47Apple >>> 14) &&& 3UL)
equal "16K Apple M1 T1SZ=17" 17UL ((tcr16k47Apple >>> 16) &&& 0x3FUL)
equal "16K Apple M1 EPD1=0" 0UL ((tcr16k47Apple >>> 23) &&& 1UL)
equal "16K Apple M1 TG1=0b01" 1UL ((tcr16k47Apple >>> 30) &&& 3UL)
equal "16K Apple M1 IPS=3 (42-bit)" 3UL ((tcr16k47Apple >>> 32) &&& 7UL)
equal "16K Apple M1 AS=1 (16-bit ASID)" 1UL ((tcr16k47Apple >>> 36) &&& 1UL)

let tcr16k48Max = ArmMmuGranule.encodeTcr ArmMmuGranule.Granule16K 48UL 48UL ArmMmuGranule.Ips48Bit false false true
equal "16K 48-bit IPS=5" 5UL ((tcr16k48Max >>> 32) &&& 7UL)

// Page-table walk & map tests on HostMem for BOTH 4 KiB and 16 KiB, 3-level & 4-level, >40-bit PA!
let runWalkSuite granule vaBits paBits (cases: (uint64 * uint64 * uint64) list) (blockCase: (uint64 * uint64 * uint64) option) =
    HostMem.reset ()
    let pSize = int64 (ArmMmuGranule.pageSize granule)
    // Allocate a 16-granule pool, ensuring alignment to granule size (16 KiB for Granule16K).
    let rawPool = uint64 (HostMem.allocPhys (pSize * 20L))
    let pMask = ArmMmuGranule.pageSize granule - 1UL
    let alignedBase = (rawPool + pMask) &&& ~~~pMask
    let poolPtrPage = uint64 (HostMem.allocPhys 4096L)
    let root = alignedBase
    // Zero root table
    for off in 0UL .. 8UL .. ArmMmuGranule.pageSize granule - 8UL do
        HostMem.writePhys (int64 (root + off)) 8 0L (int64 (root + off))
    let nextTable = root + ArmMmuGranule.pageSize granule
    HostMem.writePhys (int64 poolPtrPage) 8 (int64 nextTable) (int64 poolPtrPage)
    let poolLimit = alignedBase + uint64 (pSize * 18L)
    let attrs = 0x0060000000000700UL

    for va, pa, offset in cases do
        let ok = ArmMmuGranule.mapPage granule vaBits paBits root va pa attrs poolPtrPage poolLimit
        equal (sprintf "map %A %d-bit VA=%x -> PA=%x" granule vaBits va pa) true ok
        let walked = ArmMmuGranule.walk granule vaBits root (va + offset)
        equal (sprintf "walk %A %d-bit VA=%x+%x" granule vaBits va offset) (pa + offset) walked

    match blockCase with
    | Some (bva, bpa, boff) ->
        let ok = ArmMmuGranule.mapBlockL2 granule vaBits paBits root bva bpa attrs poolPtrPage poolLimit
        equal (sprintf "mapBlockL2 %A %d-bit VA=%x" granule vaBits bva) true ok
        let walked = ArmMmuGranule.walk granule vaBits root (bva + boff)
        equal (sprintf "walkBlockL2 %A %d-bit VA=%x+%x" granule vaBits bva boff) (bpa + boff) walked
    | None -> ()

    // Unmapped address returns Invalid
    equal (sprintf "unmapped %A %d-bit" granule vaBits) 0xFFFFFFFFFFFFFFFFUL
        (ArmMmuGranule.walk granule vaBits root 0x12340000UL)
    // PA exceeding paBits is rejected
    let tooHighPa = (1UL <<< int paBits)
    equal (sprintf "out-of-range PA %A %d-bit" granule paBits) false
        (ArmMmuGranule.mapPage granule vaBits paBits root 0x80000000UL tooHighPa attrs poolPtrPage poolLimit)

// 4 KiB 3-level (39-bit VA, 40-bit PA) + 2 MiB L2 block + upper-half TTBR1 VA
runWalkSuite ArmMmuGranule.Granule4K 39UL 40UL
    [ 0x0000000040200000UL, 0x0000000040200000UL, 0x345UL
      0xFFFFFF8040200000UL, 0x0000000040200000UL, 0xABCUL
      0x0000004000019000UL, 0x000000F012345000UL, 0xFF8UL ]
    (Some (0x0000000042000000UL, 0x0000000042000000UL, 0x1A2B3CUL))

// 4 KiB 4-level (48-bit VA, 48-bit PA >40-bit!)
runWalkSuite ArmMmuGranule.Granule4K 48UL 48UL
    [ 0x00007F0012345000UL, 0x0000A1B2C3D4E000UL, 0x123UL
      0xFFFF800098765000UL, 0x0000FEDCBA987000UL, 0x777UL ]
    (Some (0x0000100020000000UL, 0x0000B00020000000UL, 0x1FFFF8UL))

// 16 KiB 3-level (36-bit VA, 42-bit PA Apple M1!) + 32 MiB L2 block
runWalkSuite ArmMmuGranule.Granule16K 36UL 42UL
    [ 0x0000000000004000UL, 0x0000023520004000UL, 0x3FFCUL
      0xFFFFFFF040004000UL, 0x0000030000008000UL, 0x1234UL ]
    (Some (0x0000000080000000UL, 0x0000020080000000UL, 0x1ABCDEFUL))

// 16 KiB 4-level (48-bit VA covering L0 bit 47 = 0 AND bit 47 = 1, 44-bit PA!)
runWalkSuite ArmMmuGranule.Granule16K 48UL 44UL
    [ 0x0000012345674000UL, 0x0000080023524000UL, 0x2008UL
      0x0000812345678000UL, 0x0000090012348000UL, 0x3100UL
      0xFFFF800040004000UL, 0x00000A0040004000UL, 0x0040UL ]
    (Some (0x0000002000000000UL, 0x00000C0000000000UL, 0x1234567UL))

// ================================================================================
// 2. RECURSIVE FDT `ranges` TRANSLATOR & MULTI-SOC COMPATIBLE DISPATCH
// ================================================================================

suite <- "FDT Recursive Ranges"

// 2A. Apple Silicon M1-style nested SoC tree (2-level & 3-level ranges + /aliases + apple,s5l-uart + apple,aic)
do
    HostMem.reset ()
    let appleTree =
        { Name = ""
          Props = [ "#address-cells", be32Bytes [ 2u ]; "#size-cells", be32Bytes [ 2u ] ]
          Children =
            [ { Name = "aliases"
                Props = [ "serial0", strBytes "/arm-io/uart0@35200000" ]
                Children = [] }
              { Name = "chosen"
                Props = [ "stdout-path", strBytes "serial0:115200n8" ]
                Children = [] }
              { Name = "arm-io"
                Props =
                    [ "#address-cells", be32Bytes [ 2u ]
                      "#size-cells", be32Bytes [ 2u ]
                      // child 0x0_00000000 -> parent 0x2_00000000, size 0x1_00000000
                      "ranges", be32Bytes [ 0u; 0u; 2u; 0u; 1u; 0u ] ]
                Children =
                    [ { Name = "uart0@35200000"
                        Props =
                            [ "compatible", strListBytes [ "apple,t8103-uart"; "apple,s5l-uart" ]
                              "reg", be32Bytes [ 0u; 0x35200000u; 0u; 0x4000u ]
                              "status", strBytes "okay" ]
                        Children = [] }
                      { Name = "aic@3b100000"
                        Props =
                            [ "compatible", strListBytes [ "apple,t8103-aic"; "apple,aic" ]
                              "reg", be32Bytes [ 0u; 0x3b100000u; 0u; 0x8000u ] ]
                        Children = [] }
                      // 3-level nested sub-bus (1-cell child -> 2-cell arm-io -> 2-cell root)
                      { Name = "subbus@10000000"
                        Props =
                            [ "#address-cells", be32Bytes [ 1u ]
                              "#size-cells", be32Bytes [ 1u ]
                              // child 0x1000 -> arm-io 0x0_10000000, size 0x100000
                              "ranges", be32Bytes [ 0x1000u; 0u; 0x10000000u; 0x100000u ] ]
                        Children =
                            [ { Name = "dev@2400"
                                Props = [ "reg", be32Bytes [ 0x2400u; 0x1000u ] ]
                                Children = [] } ] } ] } ] }
    let dtb = loadBlobToHostMem (buildFdt appleTree)
    let bound = 0x100000UL
    equal "Apple console kind" ArmFdtRanges.ConsoleAppleS5l (ArmFdtRanges.detectConsoleKind dtb bound)
    equal "Apple console translated PA" 0x235200000UL (ArmFdtRanges.detectConsoleBase dtb bound)
    equal "Apple console size" 0x4000UL (ArmFdtRanges.detectConsoleSize dtb bound)
    equal "Apple AIC kind" ArmFdtRanges.IrqAppleAic (ArmFdtRanges.detectIrqChipKind dtb bound)
    equal "Apple AIC translated PA" 0x23b100000UL (ArmFdtRanges.detectIrqChipBase dtb bound)
    equal "Apple AIC size" 0x8000UL (ArmFdtRanges.detectIrqChipSize dtb bound)

    // Verify 3-level nested translation: 0x2400 -> (0x2400-0x1000)+0x10000000 = 0x10001400 -> +0x200000000 = 0x210001400!
    let pathBytes = Encoding.ASCII.GetBytes "/arm-io/subbus@10000000/dev@2400"
    let pathAddr = uint64 (HostMem.physToKva (HostMem.allocPhys 4096L))
    for i in 0 .. pathBytes.Length - 1 do HostMem.write (int64 pathAddr + int64 i) 1 (int64 pathBytes.[i])
    let subDev = ArmFdtRanges.findNodeByPath dtb bound pathAddr (uint64 pathBytes.Length)
    check "found 3-level nested node" (subDev <> 0UL)
    equal "3-level recursive ranges PA" 0x210001400UL (ArmFdtRanges.translateNodeRegBase dtb bound subDev 0UL)
    equal "3-level recursive ranges size" 0x1000UL (ArmFdtRanges.translateNodeRegSize dtb bound subDev 0UL)

// 2B. Qualcomm Snapdragon nested SoC (empty ranges + GENI SE UART + GICv3)
do
    HostMem.reset ()
    let qcomTree =
        { Name = ""
          Props = [ "#address-cells", be32Bytes [ 2u ]; "#size-cells", be32Bytes [ 2u ] ]
          Children =
            [ { Name = "chosen"
                Props = [ "stdout-path", strBytes "/soc@0/geniqup@8c0000/serial@18000" ]
                Children = [] }
              { Name = "soc@0"
                Props =
                    [ "#address-cells", be32Bytes [ 2u ]
                      "#size-cells", be32Bytes [ 2u ]
                      "ranges", [||] ] // empty ranges = 1:1 identity
                Children =
                    [ { Name = "geniqup@8c0000"
                        Props =
                            [ "#address-cells", be32Bytes [ 1u ]
                              "#size-cells", be32Bytes [ 1u ]
                              // child 0x0 -> parent 0x0_008c0000, size 0x40000
                              "ranges", be32Bytes [ 0u; 0u; 0x8c0000u; 0x40000u ] ]
                        Children =
                            [ { Name = "serial@18000"
                                Props =
                                    [ "compatible", strListBytes [ "qcom,geni-se-uart" ]
                                      "reg", be32Bytes [ 0x18000u; 0x4000u ] ]
                                Children = [] } ] }
                      { Name = "interrupt-controller@17a00000"
                        Props =
                            [ "compatible", strListBytes [ "arm,gic-v3" ]
                              "reg", be32Bytes [ 0u; 0x17a00000u; 0u; 0x10000u; 0u; 0x17a60000u; 0u; 0x200000u ] ]
                        Children = [] } ] } ] }
    let dtb = loadBlobToHostMem (buildFdt qcomTree)
    let bound = 0x100000UL
    equal "Snapdragon console kind" ArmFdtRanges.ConsoleQualcommGeni (ArmFdtRanges.detectConsoleKind dtb bound)
    equal "Snapdragon GENI UART PA" 0x8D8000UL (ArmFdtRanges.detectConsoleBase dtb bound)
    equal "Snapdragon GICv3 kind" ArmFdtRanges.IrqGicV3 (ArmFdtRanges.detectIrqChipKind dtb bound)
    equal "Snapdragon GICD PA" 0x17A00000UL (ArmFdtRanges.detectIrqChipBase dtb bound)
    equal "Snapdragon GICR PA" 0x17A60000UL (ArmFdtRanges.detectIrqChipReg1Base dtb bound)

// 2C. QEMU virt + PCIe 3-cell `ranges` (IO + MMIO32 + MMIO64) + GIC-400 (GICv2)
do
    HostMem.reset ()
    let qemuGicV2Pcie =
        { Name = ""
          Props = [ "#address-cells", be32Bytes [ 2u ]; "#size-cells", be32Bytes [ 2u ] ]
          Children =
            [ { Name = "chosen"
                Props = [ "stdout-path", strBytes "/pl011@9000000" ]
                Children = [] }
              { Name = "pl011@9000000"
                Props =
                    [ "compatible", strListBytes [ "arm,pl011"; "arm,primecell" ]
                      "reg", be32Bytes [ 0u; 0x9000000u; 0u; 0x1000u ] ]
                Children = [] }
              { Name = "intc@8000000"
                Props =
                    [ "compatible", strListBytes [ "arm,gic-400" ]
                      "reg", be32Bytes [ 0u; 0x8000000u; 0u; 0x10000u; 0u; 0x8010000u; 0u; 0x10000u ] ]
                Children = [] }
              { Name = "pcie@10000000"
                Props =
                    [ "compatible", strListBytes [ "pci-host-ecam-generic" ]
                      "device_type", strBytes "pci"
                      "#address-cells", be32Bytes [ 3u ]
                      "#size-cells", be32Bytes [ 2u ]
                      "bus-range", be32Bytes [ 0u; 0xFu ]
                      "reg", be32Bytes [ 0u; 0x3F000000u; 0u; 0x1000000u ]
                      "ranges", be32Bytes
                          [ // I/O: phys.hi=0x01000000, pci=0, cpu=0x3eff0000, size=0x10000
                            0x01000000u; 0u; 0u; 0u; 0x3EFF0000u; 0u; 0x10000u
                            // MMIO32: phys.hi=0x02000000, pci=0x10000000, cpu=0x10000000, size=0x2eff0000
                            0x02000000u; 0u; 0x10000000u; 0u; 0x10000000u; 0u; 0x2EFF0000u
                            // MMIO64: phys.hi=0x43000000 (prefetchable 64-bit), pci=0x80_00000000, cpu=0x80_00000000, size=0x80_00000000
                            0x43000000u; 0x80u; 0u; 0x80u; 0u; 0x80u; 0u ] ]
                Children = [] } ] }
    let dtb = loadBlobToHostMem (buildFdt qemuGicV2Pcie)
    let bound = 0x100000UL
    equal "QEMU PL011 kind" ArmFdtRanges.ConsolePl011 (ArmFdtRanges.detectConsoleKind dtb bound)
    equal "QEMU PL011 base" 0x9000000UL (ArmFdtRanges.detectConsoleBase dtb bound)
    equal "GIC-400 kind" ArmFdtRanges.IrqGicV2 (ArmFdtRanges.detectIrqChipKind dtb bound)
    equal "GIC-400 GICD base" 0x8000000UL (ArmFdtRanges.detectIrqChipBase dtb bound)
    equal "GIC-400 GICC base" 0x8010000UL (ArmFdtRanges.detectIrqChipReg1Base dtb bound)
    equal "PCIe ECAM base" 0x3F000000UL (ArmFdtRanges.pcieEcamBase dtb bound)
    equal "PCIe ECAM size" 0x1000000UL (ArmFdtRanges.pcieEcamSize dtb bound)
    equal "PCIe busStart" 0UL (ArmFdtRanges.pcieBusStart dtb bound)
    equal "PCIe busEnd" 0xFUL (ArmFdtRanges.pcieBusEnd dtb bound)
    equal "PCIe IO CPU PA" 0x3EFF0000UL (ArmFdtRanges.pcieIoBase dtb bound)
    equal "PCIe IO size" 0x10000UL (ArmFdtRanges.pcieIoSize dtb bound)
    equal "PCIe MMIO32 CPU PA" 0x10000000UL (ArmFdtRanges.pcieMmio32Base dtb bound)
    equal "PCIe MMIO32 size" 0x2EFF0000UL (ArmFdtRanges.pcieMmio32Size dtb bound)
    equal "PCIe MMIO64 CPU PA" 0x8000000000UL (ArmFdtRanges.pcieMmio64Base dtb bound)
    equal "PCIe MMIO64 size" 0x8000000000UL (ArmFdtRanges.pcieMmio64Size dtb bound)

// ================================================================================
// 3. PLUGGABLE CONSOLE & IRQCHIP HAL REGISTER-MODEL TESTS
// ================================================================================

suite <- "Console HAL Register Models"

// 3A. PL011 register model
do
    HostMem.reset ()
    let tx = ResizeArray<byte>()
    let rx = Queue<byte>([| byte 'A'; byte 'Z' |])
    let mutable frPolls = 0
    let mutable crVal = 0L
    let pl011Base = uint64 HostMem.MmioBase
    HostMem.addWindowAt (int64 pl011Base) 0x1000L
        { new IIoWindow with
            member _.Read(off, _) =
                if off = int64 ArmHal.Pl011_FR then
                    frPolls <- frPolls + 1
                    let txBusy = if frPolls = 2 then int64 ArmHal.Pl011_FR_TXFF else 0L
                    let rxEmpty = if rx.Count = 0 then int64 ArmHal.Pl011_FR_RXFE else 0L
                    txBusy ||| rxEmpty
                elif off = int64 ArmHal.Pl011_DR then
                    if rx.Count > 0 then int64 (rx.Dequeue()) else 0L
                elif off = int64 ArmHal.Pl011_CR then crVal
                else 0L
            member _.Write(off, _, v) =
                if off = int64 ArmHal.Pl011_DR then tx.Add(byte (v &&& 0xFFL))
                elif off = int64 ArmHal.Pl011_CR then crVal <- v } |> ignore
    let ops = (ArmHal.consoleOpsFor ArmFdtRanges.ConsolePl011).Value
    equal "PL011 trait name" "pl011" ops.Name
    equal "PL011 init" true (ops.Init pl011Base)
    equal "PL011 CR enabled" 0x301L crVal
    equal "PL011 put 'O'" true (ops.PutByte pl011Base 'O'B)
    equal "PL011 put 'K'" true (ops.PutByte pl011Base 'K'B)
    equal "PL011 flush" true (ops.Flush pl011Base)
    equal "PL011 TX bytes" [| 'O'B; 'K'B |] (tx.ToArray())
    equal "PL011 RX byte 1" (uint64 'A'B) (ops.TryGetByte pl011Base)
    equal "PL011 RX byte 2" (uint64 'Z'B) (ops.TryGetByte pl011Base)
    equal "PL011 RX empty" ArmHal.NoByte (ops.TryGetByte pl011Base)

// 3B. Apple S5L UART register model (UTXSTAT/UFSTAT/UTXH/URXH)
do
    HostMem.reset ()
    let tx = ResizeArray<byte>()
    let rx = Queue<byte>([| byte 'M'; byte '1' |])
    let mutable ulcon, ucon, ufcon, statPolls = 0L, 0L, 0L, 0
    let s5lBase = uint64 HostMem.MmioBase
    HostMem.addWindowAt (int64 s5lBase) 0x1000L
        { new IIoWindow with
            member _.Read(off, _) =
                if off = int64 ArmHal.S5l_UTRSTAT then
                    statPolls <- statPolls + 1
                    let rxBit = if rx.Count > 0 then int64 ArmHal.S5l_UTRSTAT_RX_READY else 0L
                    let txBits = if statPolls = 1 then 0L else int64 (ArmHal.S5l_UTRSTAT_TX_BUF_EMPTY ||| ArmHal.S5l_UTRSTAT_TX_EMPTY)
                    rxBit ||| txBits
                elif off = int64 ArmHal.S5l_UFSTAT then int64 (rx.Count &&& 0xF)
                elif off = int64 ArmHal.S5l_URXH then
                    if rx.Count > 0 then int64 (rx.Dequeue()) else 0L
                else 0L
            member _.Write(off, _, v) =
                if off = int64 ArmHal.S5l_ULCON then ulcon <- v
                elif off = int64 ArmHal.S5l_UCON then ucon <- v
                elif off = int64 ArmHal.S5l_UFCON then ufcon <- v
                elif off = int64 ArmHal.S5l_UTXH then tx.Add(byte (v &&& 0xFFL)) } |> ignore
    let ops = (ArmHal.consoleOpsFor ArmFdtRanges.ConsoleAppleS5l).Value
    equal "Apple S5L trait name" "apple-s5l-uart" ops.Name
    equal "Apple S5L init" true (ops.Init s5lBase)
    equal "Apple S5L ULCON 8N1" 3L ulcon
    equal "Apple S5L UCON" 5L ucon
    equal "Apple S5L UFCON" 7L ufcon
    equal "Apple S5L put 'H'" true (ops.PutByte s5lBase 'H'B)
    equal "Apple S5L put 'i'" true (ops.PutByte s5lBase 'i'B)
    equal "Apple S5L flush" true (ops.Flush s5lBase)
    equal "Apple S5L TX" [| 'H'B; 'i'B |] (tx.ToArray())
    equal "Apple S5L RX 1" (uint64 'M'B) (ops.TryGetByte s5lBase)
    equal "Apple S5L RX 2" (uint64 '1'B) (ops.TryGetByte s5lBase)
    equal "Apple S5L RX empty" ArmHal.NoByte (ops.TryGetByte s5lBase)

// 3C. Qualcomm GENI SE UART register model
do
    HostMem.reset ()
    let tx = ResizeArray<byte>()
    let rx = Queue<byte>([| byte 'Q' |])
    let mutable active = false
    let mutable irqStat = 0L
    let mutable txLen = 0L
    let mutable lastCmd = 0L
    let geniBase = uint64 HostMem.MmioBase
    HostMem.addWindowAt (int64 geniBase) 0x1000L
        { new IIoWindow with
            member _.Read(off, _) =
                if off = int64 ArmHal.Geni_STATUS then (if active then 1L else 0L)
                elif off = int64 ArmHal.Geni_M_IRQ_STATUS then irqStat
                elif off = int64 ArmHal.Geni_TX_FIFO_STATUS then 0L
                elif off = int64 ArmHal.Geni_RX_FIFO_STATUS then int64 rx.Count
                elif off = int64 ArmHal.Geni_RX_FIFOn then
                    if rx.Count > 0 then int64 (rx.Dequeue()) else 0L
                else 0L
            member _.Write(off, _, v) =
                if off = int64 ArmHal.Geni_M_IRQ_CLEAR then irqStat <- irqStat &&& ~~~v
                elif off = int64 ArmHal.Geni_TX_TRANS_LEN then txLen <- v
                elif off = int64 ArmHal.Geni_M_CMD0 then
                    lastCmd <- v
                    active <- true
                elif off = int64 ArmHal.Geni_TX_FIFOn then
                    tx.Add(byte (v &&& 0xFFL))
                    active <- false
                    irqStat <- irqStat ||| int64 ArmHal.Geni_M_IRQ_CMD_DONE } |> ignore
    let ops = (ArmHal.consoleOpsFor ArmFdtRanges.ConsoleQualcommGeni).Value
    equal "GENI trait name" "qcom-geni-uart" ops.Name
    equal "GENI init" true (ops.Init geniBase)
    equal "GENI put 'X'" true (ops.PutByte geniBase 'X'B)
    equal "GENI cmd UART_START_TX" (int64 ArmHal.Geni_M_CMD_UART_START_TX) lastCmd
    equal "GENI txLen" 1L txLen
    equal "GENI flush" true (ops.Flush geniBase)
    equal "GENI TX" [| 'X'B |] (tx.ToArray())
    equal "GENI RX" (uint64 'Q'B) (ops.TryGetByte geniBase)
    equal "GENI RX empty" ArmHal.NoByte (ops.TryGetByte geniBase)

suite <- "IrqChip HAL Register Models"

// 3D. GICv2 / GIC-400 register model
do
    HostMem.reset ()
    let distRegs = Dictionary<int64, int64>()
    let mutable giccCtlr, giccPmr, pendingIrq, lastEoi, lastSgir = 0L, 0L, 33L, 0L, 0L
    let distPhys =
        HostMem.addWindow 0x10000L
            { new IIoWindow with
                member _.Read(off, _) =
                    match distRegs.TryGetValue off with true, v -> v | _ -> 0L
                member _.Write(off, _, v) =
                    if off >= int64 ArmHal.GicV2_GICD_ISENABLER && off < int64 ArmHal.GicV2_GICD_ICENABLER then
                        let cur = match distRegs.TryGetValue off with true, x -> x | _ -> 0L
                        distRegs.[off] <- cur ||| v
                    elif off >= int64 ArmHal.GicV2_GICD_ICENABLER && off < int64 (ArmHal.GicV2_GICD_ICENABLER + 0x80) then
                        let enOff = off - 0x80L
                        let cur = match distRegs.TryGetValue enOff with true, x -> x | _ -> 0L
                        distRegs.[enOff] <- cur &&& ~~~v
                    elif off = int64 ArmHal.GicV2_GICD_SGIR then lastSgir <- v
                    else distRegs.[off] <- v }
    let cpuPhys =
        HostMem.addWindow 0x10000L
            { new IIoWindow with
                member _.Read(off, _) =
                    if off = int64 ArmHal.GicV2_GICC_CTLR then giccCtlr
                    elif off = int64 ArmHal.GicV2_GICC_PMR then giccPmr
                    elif off = int64 ArmHal.GicV2_GICC_IAR then
                        let r = pendingIrq
                        pendingIrq <- 1023L
                        r
                    else 0L
                member _.Write(off, _, v) =
                    if off = int64 ArmHal.GicV2_GICC_CTLR then giccCtlr <- v
                    elif off = int64 ArmHal.GicV2_GICC_PMR then giccPmr <- v
                    elif off = int64 ArmHal.GicV2_GICC_EOIR then lastEoi <- v }
    let distBase = uint64 (HostMem.mmioMap distPhys 0x10000L)
    let cpuBase = uint64 (HostMem.mmioMap cpuPhys 0x10000L)
    let ops = (ArmHal.irqChipOpsFor ArmFdtRanges.IrqGicV2).Value
    equal "GICv2 UsesFiq" false ops.UsesFiq
    equal "GICv2 init" true (ops.Init distBase cpuBase)
    equal "GICv2 PMR" 0xFFL giccPmr
    equal "GICv2 enable SPI 33" true (ops.EnableIrq distBase cpuBase 33UL)
    equal "GICv2 ack" 33UL (ops.Acknowledge cpuBase)
    equal "GICv2 ack spurious" 1023UL (ops.Acknowledge cpuBase)
    equal "GICv2 EOI" true (ops.EndOfInterrupt cpuBase 33UL)
    equal "GICv2 EOIR written" 33L lastEoi
    equal "GICv2 sendIpi CPU1 SGI 2" true (ops.SendIpi distBase 0x2UL 2UL)
    equal "GICv2 SGIR" 0x20002L lastSgir
    equal "GICv2 disable SPI 33" true (ops.DisableIrq distBase cpuBase 33UL)
    equal "GICv2 SPI 33 cleared" 0L (distRegs.[int64 (ArmHal.GicV2_GICD_ISENABLER + 4)] &&& 2L)

// 3E. GICv3 register model
do
    HostMem.reset ()
    let mutable gicdCtlr, gicrWaker, igroupr0, isenabler0, spiEn = 0L, 6L, 0L, 0L, 0L
    let distPhys =
        HostMem.addWindow 0x10000L
            { new IIoWindow with
                member _.Read(off, _) =
                    if off = int64 ArmHal.GicV3_GICD_PIDR2 then 0x30L // ArchRev = 3 (GICv3)
                    elif off = int64 ArmHal.GicV3_GICD_CTLR then gicdCtlr
                    elif off = int64 (ArmHal.GicV3_GICD_ISENABLER + 4) then spiEn
                    else 0L
                member _.Write(off, _, v) =
                    if off = int64 ArmHal.GicV3_GICD_CTLR then gicdCtlr <- v &&& ~~~0x80000000L
                    elif off = int64 (ArmHal.GicV3_GICD_ISENABLER + 4) then spiEn <- spiEn ||| v
                    elif off = int64 (ArmHal.GicV3_GICD_ICENABLER + 4) then spiEn <- spiEn &&& ~~~v }
    let redistPhys =
        HostMem.addWindow 0x20000L
            { new IIoWindow with
                member _.Read(off, _) =
                    if off = int64 ArmHal.GicV3_GICR_WAKER then gicrWaker
                    elif off = 0x10000L + int64 ArmHal.GicV3_SGI_IGROUPR0 then igroupr0
                    elif off = 0x10000L + int64 ArmHal.GicV3_SGI_ISENABLER0 then isenabler0
                    else 0L
                member _.Write(off, _, v) =
                    if off = int64 ArmHal.GicV3_GICR_WAKER then
                        gicrWaker <- if (v &&& 2L) = 0L then 0L else 6L
                    elif off = 0x10000L + int64 ArmHal.GicV3_SGI_IGROUPR0 then igroupr0 <- v
                    elif off = 0x10000L + int64 ArmHal.GicV3_SGI_ISENABLER0 then isenabler0 <- isenabler0 ||| v
                    elif off = 0x10000L + int64 ArmHal.GicV3_SGI_ICENABLER0 then isenabler0 <- isenabler0 &&& ~~~v }
    let distBase = uint64 (HostMem.mmioMap distPhys 0x10000L)
    let redistBase = uint64 (HostMem.mmioMap redistPhys 0x20000L)
    let ops = (ArmHal.irqChipOpsFor ArmFdtRanges.IrqGicV3).Value
    equal "GICv3 UsesFiq" false ops.UsesFiq
    equal "GICv3 init" true (ops.Init distBase redistBase)
    equal "GICv3 ARE+Grp1" 0x12L gicdCtlr
    equal "GICv3 enable PPI 30" true (ops.EnableIrq distBase redistBase 30UL)
    equal "GICv3 PPI 30 enabled" (1L <<< 30) isenabler0
    equal "GICv3 enable SPI 48" true (ops.EnableIrq distBase redistBase 48UL)
    equal "GICv3 SPI 48 enabled" (1L <<< 16) spiEn
    equal "GICv3 disable PPI 30" true (ops.DisableIrq distBase redistBase 30UL)
    equal "GICv3 PPI 30 disabled" 0L isenabler0

// 3F. Apple AIC v1/v2 FIQ & IPI register model
do
    HostMem.reset ()
    let aicBase = uint64 HostMem.MmioBase
    let masks = Array.zeroCreate<uint32> 4 // 128 IRQs
    let targets = Array.zeroCreate<uint32> 128
    let mutable ipiPending = 0u
    let events = Queue<uint32>([| (1u <<< 16) ||| 42u; (4u <<< 16) ||| 2u |])
    HostMem.addWindowAt (int64 aicBase) 0x8000L
        { new IIoWindow with
            member _.Read(off, _) =
                if off = int64 ArmHal.Aic_INFO then 128L
                elif off = int64 ArmHal.Aic_WHOAMI then 0L
                elif off = int64 ArmHal.Aic_EVENT then
                    if events.Count = 0 then 0L
                    else
                        let ev = events.Dequeue()
                        let evType = ev >>> 16
                        let evNum = int (ev &&& 0xFFFFu)
                        if evType = 1u then masks.[evNum >>> 5] <- masks.[evNum >>> 5] ||| (1u <<< (evNum &&& 31))
                        int64 ev
                else 0L
            member _.Write(off, _, v) =
                let u = uint32 (v &&& 0xFFFFFFFFL)
                if off = int64 ArmHal.Aic_IPI_SET then ipiPending <- ipiPending ||| u
                elif off = int64 ArmHal.Aic_IPI_CLEAR then ipiPending <- ipiPending &&& ~~~u
                elif off >= int64 ArmHal.Aic_TARGET_CPU && off < int64 (ArmHal.Aic_TARGET_CPU + 512) then
                    targets.[int (off - int64 ArmHal.Aic_TARGET_CPU) / 4] <- u
                elif off >= int64 ArmHal.Aic_MASK_SET && off < int64 (ArmHal.Aic_MASK_SET + 16) then
                    let idx = int (off - int64 ArmHal.Aic_MASK_SET) / 4
                    masks.[idx] <- masks.[idx] ||| u
                elif off >= int64 ArmHal.Aic_MASK_CLR && off < int64 (ArmHal.Aic_MASK_CLR + 16) then
                    let idx = int (off - int64 ArmHal.Aic_MASK_CLR) / 4
                    masks.[idx] <- masks.[idx] &&& ~~~u } |> ignore
    let ops = (ArmHal.irqChipOpsFor ArmFdtRanges.IrqAppleAic).Value
    equal "Apple AIC UsesFiq" true ops.UsesFiq
    equal "Apple AIC init" true (ops.Init aicBase 0UL)
    equal "Apple AIC all masked initially" 0xFFFFFFFFu masks.[1]
    equal "Apple AIC enable IRQ 42" true (ops.EnableIrq aicBase 0UL 42UL)
    equal "Apple AIC target CPU0" 1u targets.[42]
    equal "Apple AIC IRQ 42 unmasked" 0u (masks.[1] &&& (1u <<< 10))
    // Acknowledge HW IRQ 42 -> auto-masks it
    let evHw = ops.Acknowledge aicBase
    equal "Apple AIC event type HW" ArmHal.AicEventHw (ArmHal.appleAicEventType evHw)
    equal "Apple AIC event num 42" 42UL (ArmHal.appleAicEventNum evHw)
    equal "Apple AIC auto-masked on ack" (1u <<< 10) (masks.[1] &&& (1u <<< 10))
    // EOI unmasks HW IRQ 42
    equal "Apple AIC HW EOI" true (ops.EndOfInterrupt aicBase evHw)
    equal "Apple AIC unmasked after EOI" 0u (masks.[1] &&& (1u <<< 10))
    // Send self IPI -> acknowledge -> EOI clears IPI
    equal "Apple AIC send self IPI" true (ops.SendIpi aicBase 0UL 1UL)
    equal "Apple AIC IPI_SET self bit" 0x80000000u ipiPending
    let evIpi = ops.Acknowledge aicBase
    equal "Apple AIC event type IPI" ArmHal.AicEventIpi (ArmHal.appleAicEventType evIpi)
    equal "Apple AIC IPI EOI" true (ops.EndOfInterrupt aicBase evIpi)
    equal "Apple AIC IPI cleared" 0u ipiPending
    // AIC v2 parameterized helpers
    equal "Apple AIC v2 mask" true (ArmHal.appleAicV2Mask aicBase ArmHal.Aic_MASK_SET 42UL)
    equal "Apple AIC v2 masked" (1u <<< 10) (masks.[1] &&& (1u <<< 10))
    equal "Apple AIC v2 unmask" true (ArmHal.appleAicV2Unmask aicBase ArmHal.Aic_MASK_CLR 42UL)
    equal "Apple AIC v2 unmasked" 0u (masks.[1] &&& (1u <<< 10))

// ================================================================================
// 4. TTBR1/TTBR0 SPLIT, ASID, TLBI ASIDE1IS & TPIDR_EL0 SAVE/RESTORE
// ================================================================================

suite <- "TTBR1/TTBR0 Split, ASID & TPIDR_EL0"

equal "kernelVaBase 39-bit" 0xFFFFFF8000000000UL (ArmMmuGranule.kernelVaBase 39UL)
equal "kernelVaBase 47-bit" 0xFFFF800000000000UL (ArmMmuGranule.kernelVaBase 47UL)
equal "kernelVaBase 48-bit" 0xFFFF000000000000UL (ArmMmuGranule.kernelVaBase 48UL)
check "isKernelVa 39-bit" (ArmMmuGranule.isKernelVa 39UL 0xFFFFFF8040200000UL)
check "not isKernelVa lower" (not (ArmMmuGranule.isKernelVa 39UL 0x0000004000000000UL))
check "isUserVa lower" (ArmMmuGranule.isUserVa 39UL 0x0000004000000000UL)
equal "paToKernelVa 39-bit" 0xFFFFFF8040200000UL (ArmMmuGranule.paToKernelVa 39UL 0x40200000UL)
equal "ttbrWithAsid" 0x000200004127A000UL (ArmMmuGranule.ttbrWithAsid 0x4127A000UL 2UL)
equal "asidOfTtbr" 2UL (ArmMmuGranule.asidOfTtbr 0x000200004127A000UL)
equal "rootOfTtbr" 0x4127A000UL (ArmMmuGranule.rootOfTtbr 0x000200004127A000UL)
equal "TLBI ASIDE1IS operand ASID=1" 0x0001000000000000UL (ArmMmuGranule.tlbiAside1isOperand 1UL)
equal "TLBI ASIDE1IS operand ASID=255" 0x00FF000000000000UL (ArmMmuGranule.tlbiAside1isOperand 255UL)
equal "TLBI VAE1IS operand" 0x0002000004000019UL (ArmMmuGranule.tlbiVae1isOperand 2UL 0x4000019000UL)

// Pure split TTBR0_EL1 (EL0-only L1 root with ZERO kernel entries!)
do
    HostMem.reset ()
    let taskPages = 0x214L
    let task0 = uint64 (HostMem.allocPhys (taskPages * 4096L))
    let task1 = uint64 (HostMem.allocPhys (taskPages * 4096L))
    let textSrc = uint64 (HostMem.allocPhys 4096L)
    HostMem.writePhys (int64 textSrc) 8 0xD503201FD503201FL (int64 textSrc)
    let ttbr0_1 = ArmUserSpace.buildSplitTask task0 textSrc 4096UL 1UL
    let ttbr0_2 = ArmUserSpace.buildSplitTask task1 textSrc 4096UL 2UL
    equal "split TTBR0 ASID 1" 1UL (ArmMmuGranule.asidOfTtbr ttbr0_1)
    equal "split TTBR0 ASID 2" 2UL (ArmMmuGranule.asidOfTtbr ttbr0_2)
    let root1 = ArmMmuGranule.rootOfTtbr ttbr0_1
    let root2 = ArmMmuGranule.rootOfTtbr ttbr0_2
    // Verify EVERY L1 slot except slot 256 (0x4000000000) is ZERO (no kernel entries in TTBR0!)
    let mutable nonUserEntries = 0
    for slot in 0UL .. 511UL do
        let e1 = uint64 (HostMem.readPhys (int64 (root1 + slot * 8UL)) 8 (int64 (root1 + slot * 8UL)))
        let e2 = uint64 (HostMem.readPhys (int64 (root2 + slot * 8UL)) 8 (int64 (root2 + slot * 8UL)))
        if slot <> 256UL && (e1 <> 0UL || e2 <> 0UL) then nonUserEntries <- nonUserEntries + 1
    equal "split TTBR0 has ZERO kernel L1 entries" 0 nonUserEntries
    // Verify EL0 user text/data/stack translate to distinct physical pages per ASID!
    let dataPa1 = ArmMmuGranule.walk ArmMmuGranule.Granule4K 39UL root1 0x4000011000UL
    let dataPa2 = ArmMmuGranule.walk ArmMmuGranule.Granule4K 39UL root2 0x4000011000UL
    equal "ASID 1 user data PA" (task0 + 0x3000UL) dataPa1
    equal "ASID 2 user data PA" (task1 + 0x3000UL) dataPa2
    check "ASID 1 & 2 user data isolated" (dataPa1 <> dataPa2)
    // Kernel PA 0x40200000 is completely UNMAPPED in split TTBR0!
    equal "kernel PA unmapped in split TTBR0" 0xFFFFFFFFFFFFFFFFUL
        (ArmMmuGranule.walk ArmMmuGranule.Granule4K 39UL root1 0x40200000UL)

// TPIDR_EL0 per-thread enforcement in ArmInterrupt
do
    HostMem.reset ()
    let page () = uint64 (HostMem.physToKva (HostMem.allocPhys 4096L))
    let boot = page ()
    let state = boot + 0x200UL
    let labels = page ()
    let frame0 = page () + 4096UL - 816UL
    let frame1 = page () + 4096UL - 816UL
    let priv0 = page ()
    let priv1 = page ()
    let ep = page ()
    let wr a v = HostMem.write (int64 a) 8 (int64 v)
    let rd a = uint64 (HostMem.read (int64 a) 8)
    wr (boot + 0x1B8UL) (uint64 (HostMem.kvaToPhys (int64 ep)))
    wr (boot + 0xB00UL) 1UL
    wr (boot + 0x180UL) ((1UL <<< 48) ||| 0x40020000UL)
    wr (boot + 0x188UL) ((2UL <<< 48) ||| 0x40024000UL)
    wr (boot + 0x190UL) priv0
    wr (boot + 0x198UL) priv1
    wr priv0 1UL
    wr priv1 2UL
    equal "initIpc for TLS test" 1UL (ArmInterrupt.initIpc state)
    wr (state + 32UL) 30UL
    wr (state + 40UL) 250000UL
    wr (state + 216UL) labels
    wr labels 0x40300000UL
    wr (labels + 8UL) 0x40300100UL
    wr (labels + 80UL) 0x40300080UL
    wr (labels + 88UL) 0x403000F0UL
    for idx, f in [ 0UL, frame0; 1UL, frame1 ] do
        for off in 0UL .. 8UL .. 808UL do wr (f + off) 0UL
        wr (state + 56UL + idx * 8UL) f
        wr (f + 248UL) 0x4000000000UL
        wr (f + 256UL) 0x340UL
        wr (f + 280UL) 0x4000017000UL
        wr (f + 784UL) (idx + 1UL)
        wr (f + 800UL) (0x4000011300UL + ((idx + 1UL) <<< 8) + ((idx + 1UL) <<< 4)) // 0x4000011410 / 0x4000011520
        wr (f + 808UL) (rd (boot + 0x180UL + idx * 8UL))
    // Valid tick switches task 0 -> task 1 and records task 0's TPIDR_EL0
    let next1 = ArmInterrupt.irqTick state frame0 30UL
    equal "tick0 switches to frame1" frame1 next1
    equal "recorded task0 TPIDR_EL0" 0x4000011410UL (rd (boot + 0xD48UL))
    equal "TPIDR checks count = 1" 1UL (rd (boot + 0xD58UL))
    // Second tick switches task 1 -> task 0 and records task 1's TPIDR_EL0
    let next0 = ArmInterrupt.irqTick state frame1 30UL
    equal "tick1 switches to frame0" frame0 next0
    equal "recorded task1 TPIDR_EL0" 0x4000011520UL (rd (boot + 0xD50UL))
    equal "TPIDR checks count = 2" 2UL (rd (boot + 0xD58UL))
    // Cross-task TLS leak (task 1's TPIDR placed in task 0's frame) MUST be rejected!
    wr (frame0 + 800UL) 0x4000011520UL
    equal "cross-task TPIDR_EL0 leak rejected" 0UL (ArmInterrupt.irqTick state frame0 30UL)

// ================================================================================
// 5. PCIE ECAM CONFIG-SPACE OFFSET, BUS SCAN & BAR SIZING
// ================================================================================

suite <- "PCIe ECAM & BAR Sizing"

equal "ECAM offset (0,0,0,0)" 0x0UL (ArmPcie.ecamOffset 0UL 0UL 0UL 0UL)
equal "ECAM offset (0,1,0,0x10)" 0x8010UL (ArmPcie.ecamOffset 0UL 1UL 0UL 0x10UL)
equal "ECAM offset (0,1,3,0x14)" 0xB014UL (ArmPcie.ecamOffset 0UL 1UL 3UL 0x14UL)
equal "ECAM offset (3,31,7,0xFC)" 0x3FF0FCUL (ArmPcie.ecamOffset 3UL 31UL 7UL 0xFCUL)

do
    HostMem.reset ()
    let ecamBase = uint64 HostMem.MmioBase
    let ecamSize = 0x100000UL // bus 0 (1 MiB)
    // Simulated PCIe devices on bus 0:
    //   dev 0 fn 0: QEMU PCIe Host Bridge (1b36:0008), header type 0
    //   dev 1 fn 0: VirtIO-PCI Input (1af4:1052), multi-function (0x80)
    //       BAR0: 32-bit Mem BAR, 64 KiB (mask 0xFFFF0000), init = 0x10000000
    //       BAR1: I/O BAR, 256 bytes (mask 0xFFFFFF01), init = 0x0000C001
    //       BAR2/3: 64-bit Mem BAR, 16 MiB (mask 0xFFFFFFFF_FF000004), init = 0x00000080_01000004
    //       BAR4: unimplemented (0)
    //   dev 1 fn 1: VirtIO-PCI GPU (1af4:1050)
    let mutable bar0 = 0x10000000u
    let mutable bar1 = 0x0000C001u
    let mutable bar2 = 0x01000004u
    let mutable bar3 = 0x00000080u
    HostMem.addWindowAt (int64 ecamBase) (int64 ecamSize)
        { new IIoWindow with
            member _.Read(off, _) =
                let uoff = uint64 off
                if uoff = ArmPcie.ecamOffset 0UL 0UL 0UL 0x00UL then 0x00081B36L
                elif uoff = ArmPcie.ecamOffset 0UL 0UL 0UL 0x0CUL then 0x00000000L
                elif uoff = ArmPcie.ecamOffset 0UL 1UL 0UL 0x00UL then 0x10521AF4L
                elif uoff = ArmPcie.ecamOffset 0UL 1UL 0UL 0x0CUL then 0x00800000L // multi-function
                elif uoff = ArmPcie.ecamOffset 0UL 1UL 0UL 0x10UL then int64 bar0
                elif uoff = ArmPcie.ecamOffset 0UL 1UL 0UL 0x14UL then int64 bar1
                elif uoff = ArmPcie.ecamOffset 0UL 1UL 0UL 0x18UL then int64 bar2
                elif uoff = ArmPcie.ecamOffset 0UL 1UL 0UL 0x1CUL then int64 bar3
                elif uoff = ArmPcie.ecamOffset 0UL 1UL 0UL 0x20UL then 0L
                elif uoff = ArmPcie.ecamOffset 0UL 1UL 1UL 0x00UL then 0x10501AF4L
                else 0xFFFFFFFFL
            member _.Write(off, _, v) =
                let uoff = uint64 off
                let u = uint32 (v &&& 0xFFFFFFFFL)
                if uoff = ArmPcie.ecamOffset 0UL 1UL 0UL 0x10UL then
                    bar0 <- if u = 0xFFFFFFFFu then 0xFFFF0000u else (u &&& 0xFFFF0000u)
                elif uoff = ArmPcie.ecamOffset 0UL 1UL 0UL 0x14UL then
                    bar1 <- if u = 0xFFFFFFFFu then 0xFFFFFF01u else ((u &&& 0xFFFFFF00u) ||| 1u)
                elif uoff = ArmPcie.ecamOffset 0UL 1UL 0UL 0x18UL then
                    bar2 <- if u = 0xFFFFFFFFu then 0xFF000004u else ((u &&& 0xFF000000u) ||| 4u)
                elif uoff = ArmPcie.ecamOffset 0UL 1UL 0UL 0x1CUL then
                    bar3 <- u } |> ignore

    let boot = uint64 (HostMem.physToKva (HostMem.allocPhys 4096L))
    let count = ArmPcie.scanBus0 ecamBase ecamSize boot
    equal "PCIe bus 0 discovered count" 3UL count
    equal "PCIe dev0 host bridge ID" 0x00081B36UL (uint64 (HostMem.read (int64 boot + 0xD88L) 8))
    equal "PCIe first VirtIO PCI ID" 0x10521AF4UL (uint64 (HostMem.read (int64 boot + 0xD90L) 8))

    // BAR sizing & restoration
    equal "32-bit Mem BAR0 size (64 KiB)" 0x10000UL (ArmPcie.probeBarSize ecamBase ecamSize 0UL 1UL 0UL 0UL)
    equal "BAR0 restored" 0x10000000u bar0
    equal "I/O BAR1 size (256 B)" 0x100UL (ArmPcie.probeBarSize ecamBase ecamSize 0UL 1UL 0UL 1UL)
    equal "BAR1 restored" 0x0000C001u bar1
    equal "64-bit Mem BAR2/3 size (16 MiB)" 0x1000000UL (ArmPcie.probeBarSize ecamBase ecamSize 0UL 1UL 0UL 2UL)
    equal "BAR2 restored" 0x01000004u bar2
    equal "BAR3 restored" 0x00000080u bar3
    equal "unimplemented BAR4 size" 0UL (ArmPcie.probeBarSize ecamBase ecamSize 0UL 1UL 0UL 4UL)

// ================================================================================
// 6. VIRTIO 1.0 PCI CAPABILITIES, MULTI-INPUT CLASSIFICATION & ARM64 DESKTOP SHELL
// ================================================================================

suite <- "VirtIO-PCI Caps & Input Classify"

// 6A. desktopMode bootargs parsing
do
    HostMem.reset ()
    let mkDtb (args: string) =
        let tree =
            { Name = ""
              Props = [ "#address-cells", be32Bytes [ 2u ]; "#size-cells", be32Bytes [ 2u ] ]
              Children =
                [ { Name = "chosen"
                    Props = [ "bootargs", strBytes args ]
                    Children = [] } ] }
        loadBlobToHostMem (buildFdt tree)
    equal "desktopMode=0 when absent" 0UL (ArmPlatform.desktopMode (mkDtb "rbt.blk_fixture=0123456789abcdef") 0x100000UL)
    equal "desktopMode=1 for rbt.desktop=1" 1UL (ArmPlatform.desktopMode (mkDtb "rbt.desktop=1") 0x100000UL)
    equal "desktopMode=2 for rbt.desktop=2" 2UL (ArmPlatform.desktopMode (mkDtb "console=pl011 rbt.desktop=2") 0x100000UL)

// 6B. PCIe BAR assignment + VirtIO 1.0 PCI capability chain parser
do
    HostMem.reset ()
    let ecamBase = uint64 HostMem.MmioBase
    let ecamSize = 0x100000UL
    let mutable cmdReg = 0x00100000u // Status bit 4 = Capabilities List
    let mutable bar4Lo = 0x00000004u // 64-bit unassigned BAR4, 16 KiB
    let mutable bar4Hi = 0u
    HostMem.addWindowAt (int64 ecamBase) (int64 ecamSize)
        { new IIoWindow with
            member _.Read(off, _) =
                let uoff = uint64 off
                let baseOff = ArmPcie.ecamOffset 0UL 2UL 0UL 0UL
                if uoff < baseOff || uoff >= baseOff + 0x100UL then 0xFFFFFFFFL
                else
                    match uoff - baseOff with
                    | 0x00UL -> 0x10501AF4L // VirtIO-GPU PCI
                    | 0x04UL -> int64 cmdReg
                    | 0x20UL -> int64 bar4Lo
                    | 0x24UL -> int64 bar4Hi
                    | 0x34UL -> 0x40L       // CapPtr -> 0x40
                    // Cap 1 @ 0x40: COMMON_CFG (type=1, bar=4, off=0x0000) -> next 0x50
                    | 0x40UL -> 0x01105009L
                    | 0x44UL -> 0x00000004L
                    | 0x48UL -> 0x00000000L
                    | 0x4CUL -> 0x00001000L
                    // Cap 2 @ 0x50: NOTIFY_CFG (type=2, bar=4, off=0x1000, mul=4) -> next 0x64
                    | 0x50UL -> 0x02146409L
                    | 0x54UL -> 0x00000004L
                    | 0x58UL -> 0x00001000L
                    | 0x5CUL -> 0x00001000L
                    | 0x60UL -> 0x00000004L
                    // Cap 3 @ 0x64: DEVICE_CFG (type=4, bar=4, off=0x2000) -> next 0x00
                    | 0x64UL -> 0x04100009L
                    | 0x68UL -> 0x00000004L
                    | 0x6CUL -> 0x00002000L
                    | 0x70UL -> 0x00001000L
                    | _ -> 0L
            member _.Write(off, _, v) =
                let uoff = uint64 off
                let baseOff = ArmPcie.ecamOffset 0UL 2UL 0UL 0UL
                let u = uint32 (v &&& 0xFFFFFFFFL)
                if uoff = baseOff + 0x04UL then cmdReg <- (cmdReg &&& 0xFFFF0000u) ||| (u &&& 0xFFFFu)
                elif uoff = baseOff + 0x20UL then
                    bar4Lo <- if u = 0xFFFFFFFFu then 0xFFFFC004u else ((u &&& 0xFFFFC000u) ||| 4u)
                elif uoff = baseOff + 0x24UL then bar4Hi <- u } |> ignore

    let nextCur = ArmPcie.assignBarsAndEnable ecamBase ecamSize 0x10000000UL 0x11000000UL 0UL 2UL 0UL 0x10000000UL
    equal "BAR4 assigned 16 KiB" 0x10004000UL nextCur
    equal "PCI MEM+BUSMASTER enabled" 6u (cmdReg &&& 6u)
    let desc = uint64 (HostMem.physToKva (HostMem.allocPhys 4096L))
    equal "parseVirtioCaps ok" true (ArmPcie.parseVirtioCaps ecamBase ecamSize 0UL 2UL 0UL desc)
    equal "COMMON_CFG addr" 0x10000000UL (uint64 (HostMem.read (int64 desc) 8))
    equal "NOTIFY_CFG addr" 0x10001000UL (uint64 (HostMem.read (int64 desc + 8L) 8))
    equal "NOTIFY_CFG mul" 4UL (uint64 (HostMem.read (int64 desc + 16L) 8))
    equal "DEVICE_CFG addr" 0x10002000UL (uint64 (HostMem.read (int64 desc + 32L) 8))

// 6C. VirtIO-Input EV_ABS (tablet) vs EV_KEY (keyboard) classification
do
    HostMem.reset ()
    let mkInputCfg (hasAbs: bool) (hasKey: bool) =
        let mutable sel, sub = 0, 0
        let phys =
            HostMem.addWindow 0x1000L
                { new IIoWindow with
                    member _.Read(off, _) =
                        if off = 2L && sel = 0x11 then
                            if sub = 0x03 && hasAbs then 4L
                            elif sub = 0x01 && hasKey then 16L
                            else 0L
                        else 0L
                    member _.Write(off, _, v) =
                        if off = 0L then sel <- int (v &&& 0xFFL)
                        elif off = 1L then sub <- int (v &&& 0xFFL) }
        uint64 (HostMem.mmioMap phys 0x1000L)
    equal "classify tablet (EV_ABS)" ArmPcie.InputKindTablet (ArmPcie.inputClassify (mkInputCfg true true))
    equal "classify keyboard (EV_KEY)" ArmPcie.InputKindKeyboard (ArmPcie.inputClassify (mkInputCfg false true))

suite <- "ARM64 Desktop Shell (Prism + Spine + Sumi)"

do
    HostMem.reset ()
    let sw, sh = 1024UL, 768UL
    let gpuScratch = uint64 (HostMem.physToKva (HostMem.allocPhys (int64 (8192UL + sw * sh * 4UL))))
    let ioScratch = uint64 (HostMem.physToKva (HostMem.allocPhys (int64 (0x8000UL))))
    let st = ioScratch + 0x5000UL
    HostMem.write (int64 (st + 0x128UL)) 8 (int64 gpuScratch)
    HostMem.write (int64 (st + 0x130UL)) 8 (int64 ioScratch)
    ArmDesktop.initLayout st sw sh
    ArmDesktop.renderScene st

    // Verify Prism top panel (Washi #F5F2EB) and hanko vermilion (#C93B2B) rendered into FB
    let fb = gpuScratch + 8192UL
    let px x y = uint64 (HostMem.read (int64 (fb + (y * sw + x) * 4UL)) 4) &&& 0xFFFFFFFFUL
    equal "Prism hanko vermilion pixel" ArmDesktop.ColVermilion (px 13UL 10UL)
    equal "Prism top panel washi pixel" ArmDesktop.ColWashi (px 190UL 10UL)
    equal "Backdrop warm stone pixel" ArmDesktop.ColBackdrop (px 5UL 60UL)
    // Verify detached Spine gap shows shadow + backdrop between Spine (22..50) and Notes body (55..)
    equal "Notes focused Spine ink pixel" ArmDesktop.ColInk (px 26UL 60UL)
    equal "Notes Spine architectural shadow" ArmDesktop.ColShadow (px 51UL 100UL)
    equal "Notes Spine 5px transparent gap" ArmDesktop.ColBackdrop (px 54UL 100UL)
    equal "Notes body elevated washi" ArmDesktop.ColWashiElev (px 100UL 200UL)

    // Hit-test Spine vs Body
    equal "hitTest Notes Spine" ((1UL <<< 8) ||| 0UL) (ArmDesktop.hitTestWindow st 36UL 140UL)
    equal "hitTest Notes Body" ((2UL <<< 8) ||| 0UL) (ArmDesktop.hitTestWindow st 150UL 200UL)
    equal "hitTest backdrop" 0xFFUL (ArmDesktop.hitTestWindow st 52UL 100UL)

    // Drag Notes by Spine (+14, +18)
    ArmDesktop.handlePointerMove st 36UL 140UL
    ArmDesktop.handlePointerButton st true
    ArmDesktop.handlePointerMove st 50UL 158UL
    ArmDesktop.handlePointerButton st false
    equal "Notes dragged X" 36UL (uint64 (HostMem.read (int64 (st + 0x200UL)) 8))
    equal "Notes dragged Y" 74UL (uint64 (HostMem.read (int64 (st + 0x208UL)) 8))

    // Keyboard typing + Backspace
    let beforeLen = uint64 (HostMem.read (int64 (st + 0x0D0UL)) 8)
    equal "evdev 'A' -> 65" 65UL (ArmDesktop.evdevToAscii 30UL false)
    equal "evdev Shift+'1' -> '!'" 33UL (ArmDesktop.evdevToAscii 2UL true)
    ArmDesktop.handleKeyEvent st 30UL 1UL // 'A'
    ArmDesktop.handleKeyEvent st 48UL 1UL // 'B'
    equal "Notes len +2 after typing AB" (beforeLen + 2UL) (uint64 (HostMem.read (int64 (st + 0x0D0UL)) 8))
    ArmDesktop.handleKeyEvent st 14UL 1UL // Backspace
    equal "Notes len +1 after Backspace" (beforeLen + 1UL) (uint64 (HostMem.read (int64 (st + 0x0D0UL)) 8))

    // 1280x800 4-window layout + RO Clock Page seqlock + live EL0 spawn trigger
    let boot = uint64 (HostMem.physToKva (HostMem.allocPhys 4096L))
    HostMem.write (int64 (st + 0x120UL)) 8 (int64 boot)
    HostMem.write (int64 (boot + 0xB00UL)) 8 2L          // Epoch = 2
    HostMem.write (int64 (boot + 0xE10UL)) 8 24000000L   // 24 MHz Apple M1 timer
    HostMem.write (int64 (boot + 0xE18UL)) 8 1000000L
    HostMem.write (int64 (boot + 0xE20UL)) 8 13000000L   // +12M ticks = 500 ms
    let ms = ArmDesktop.updateClockPage st
    equal "RO Clock Page uptimeMs" 500UL ms
    let clkPage = ioScratch + ArmDesktop.ClockPageOffset
    equal "RO Clock Page magic" ArmDesktop.ClockMagic (uint64 (HostMem.read (int64 clkPage) 8))
    equal "RO Clock Page even seq" 0UL (uint64 (HostMem.read (int64 (clkPage + 8UL)) 8) &&& 1UL)
    equal "RO Clock Page epoch" 2UL (uint64 (HostMem.read (int64 (clkPage + 48UL)) 8))
    ArmDesktop.requestEl0Spawn st 1UL
    equal "EL0 spawn requested" 1UL (uint64 (HostMem.read (int64 (st + 0x150UL)) 8))
    check "EL0 live challenge nonzero" (uint64 (HostMem.read (int64 (boot + 0xE00UL)) 8) <> 0UL)

// ---- Summary -------------------------------------------------------------------

if failures.Count > 0 then
    for f in Seq.truncate 40 failures do eprintfn "FAIL: %s" f
    eprintfn "%d failures in %d checks" failures.Count checks
    exit 1
printfn "arm64 hal: %d checks passed" checks
