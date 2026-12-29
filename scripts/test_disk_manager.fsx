#load "../os/cap_rpc.fs"
#load "../services/storage/block_lease.fs"
#load "../services/storage/block_pool.fs"
#load "../os/user_process.fs"
#load "../os/shm.fs"
#load "../os/chan.fs"
#load "../services/storage/block_cap.fs"
#load "../lib/storage/disk_part.fs"
#load "../services/storage/disk_admin.fs"

open System
open System.Diagnostics
open System.IO

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let expectPartOk (name: string) (r: DiskPart.PartResult<'T>) : 'T =
    match r with
    | DiskPart.Ok v ->
        passed <- passed + 1
        v
    | DiskPart.Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected Ok, got Err %A" name e

let expectPartErr (name: string) (want: DiskPart.PartError) (r: DiskPart.PartResult<'T>) =
    match r with
    | DiskPart.Err e when e = want -> passed <- passed + 1
    | other ->
        failed <- failed + 1
        printfn "FAIL: %s expected Err %A, got %A" name want other

let expectBlkOk (name: string) (r: BlockCap.BlockResult<'T>) : 'T =
    match r with
    | BlockCap.Ok v ->
        passed <- passed + 1
        v
    | BlockCap.Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected BlockCap.Ok, got Err %A" name e

let expectBlkErr (name: string) (want: BlockCap.BlockError) (r: BlockCap.BlockResult<'T>) =
    match r with
    | BlockCap.Err e when e = want -> passed <- passed + 1
    | other ->
        failed <- failed + 1
        printfn "FAIL: %s expected BlockCap.Err %A, got %A" name want other

let makePattern (seed: int) (len: int) : byte[] =
    Array.init len (fun i -> byte ((seed * 37 + i * 19 + (i >>> 8) * 11) &&& 0xFF))

let runTool (exe: string) (args: string) : int * string =
    let psi = ProcessStartInfo(exe, args)
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.UseShellExecute <- false
    use p = Process.Start(psi)
    let out = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd()
    p.WaitForExit()
    (p.ExitCode, out)

// ============================================================================
// 1. GPT unit tests on BlockCap.createMemory (512B sectors)
// ============================================================================
printfn "--- GPT unit tests ---"
let mib8Blocks = 8 * 2048 // 8 MiB in 512B sectors
let rawMem = Array.zeroCreate<byte> (mib8Blocks * 512)
let cap = expectBlkOk "ofMemory 8 MiB" (BlockCap.ofMemory rawMem 512 BlockCap.fullRights)

let t0 = expectPartOk "initGpt 8 MiB" (DiskPart.initGpt cap)
check "initGpt protective mbr" t0.HasProtectiveMbr
check "initGpt 0 partitions" (t0.Partitions.Length = 0)
check "initGpt usable start 34" (t0.FirstUsableLba = 34L)
check "initGpt usable end" (t0.LastUsableLba = int64 mib8Blocks - 34L)

let v0 = expectPartOk "validateGpt empty" (DiskPart.validateGpt cap)
check "validateGpt primary+backup valid" (v0.PrimaryValid && v0.BackupValid && not v0.UsedBackup)

// Create 2 MiB EFI at 1 MiB (auto-placed when startMiB=0)
let idx0 = expectPartOk "create EFI 2M auto" (DiskPart.createPartition cap 0L 2L DiskPart.EfiSystem "EFI System")
check "EFI slot 0" (idx0 = 0)

// Create 3 MiB RbtOsRoot at 3 MiB
let idx1 = expectPartOk "create Root 3M @3M" (DiskPart.createPartition cap 3L 3L DiskPart.RbtOsRoot "RBTOS-ROOT")
check "Root slot 1" (idx1 = 1)

// Reject overlap & out-of-bounds
expectPartErr "reject overlap" DiskPart.Overlap (DiskPart.createPartition cap 2L 2L DiskPart.BasicData "BAD")
expectPartErr "reject exact overlap" DiskPart.Overlap (DiskPart.createPartition cap 3L 1L DiskPart.LinuxFs "BAD2")
expectPartErr "reject out of bounds" DiskPart.OutOfBounds (DiskPart.createPartition cap 5L 10L DiskPart.BasicData "OOB")
expectPartErr "reject zero size" DiskPart.InvalidArg (DiskPart.createPartition cap 1L 0L DiskPart.BasicData "ZERO")

// Verify parsed partitions & free extents
let t1 = expectPartOk "parseDisk 2 parts" (DiskPart.parseDisk cap)
check "2 partitions parsed" (t1.Partitions.Length = 2)
check "p0 aligned to 2048" (t1.Partitions.[0].FirstLba = 2048L && t1.Partitions.[0].LastLba = 6143L)
check "p0 name UTF-16LE" (t1.Partitions.[0].Name = "EFI System")
check "p0 type EfiSystem" (t1.Partitions.[0].Type = DiskPart.EfiSystem)
check "p1 starts at 6144" (t1.Partitions.[1].FirstLba = 6144L && t1.Partitions.[1].LastLba = 12287L)
check "p1 name" (t1.Partitions.[1].Name = "RBTOS-ROOT")
check "p1 type RbtOsRoot" (t1.Partitions.[1].Type = DiskPart.RbtOsRoot)

let exts = DiskPart.freeExtents t1
check "free extents count = 2" (exts.Length = 2) // [34..2047] and [12288..lastUsable]
let runOpt = DiskPart.findFreeRun t1 2048L DiskPart.SectorsPerMiB
check "findFreeRun 1 MiB aligned" (runOpt.IsSome && runOpt.Value.FirstLba = 12288L)

// Delete partition 0, validate backup stays in sync
expectPartOk "deletePartition 0" (DiskPart.deletePartition cap 0)
expectPartErr "deletePartition 0 again NotFound" DiskPart.NotFound (DiskPart.deletePartition cap 0)
let t2 = expectPartOk "validateGpt after delete" (DiskPart.validateGpt cap)
check "1 partition remains" (t2.Partitions.Length = 1 && t2.Partitions.[0].Index = 1)

// Corrupt primary GPT header byte -> validateGpt fails, parseDisk recovers from backup
let savedHdrByte = rawMem.[512 + 40]
rawMem.[512 + 40] <- rawMem.[512 + 40] ^^^ 0xFFuy
expectPartErr "validateGpt rejects corrupt primary CRC" DiskPart.BadHeaderCrc (DiskPart.validateGpt cap)
let tRec = expectPartOk "parseDisk recovers from backup" (DiskPart.parseDisk cap)
check "recovered used backup" (not tRec.PrimaryValid && tRec.BackupValid && tRec.UsedBackup)
check "recovered kept partition 1" (tRec.Partitions.Length = 1 && tRec.Partitions.[0].Name = "RBTOS-ROOT")

// Corrupt backup GPT header too -> parseDisk rejects
let bakOff = (mib8Blocks - 1) * 512
let savedBakByte = rawMem.[bakOff + 40]
rawMem.[bakOff + 40] <- rawMem.[bakOff + 40] ^^^ 0xFFuy
expectPartErr "parseDisk rejects both corrupt" DiskPart.BadHeaderCrc (DiskPart.parseDisk cap)
rawMem.[512 + 40] <- savedHdrByte
rawMem.[bakOff + 40] <- savedBakByte

// Corrupt primary entry array CRC
let savedEntByte = rawMem.[2 * 512 + 56]
rawMem.[2 * 512 + 56] <- rawMem.[2 * 512 + 56] ^^^ 0x01uy
expectPartErr "validateGpt rejects corrupt entry CRC" DiskPart.BadEntryCrc (DiskPart.validateGpt cap)
rawMem.[2 * 512 + 56] <- savedEntByte
expectPartOk "validateGpt passes restored" (DiskPart.validateGpt cap) |> ignore

// 4 KiB logical block size compatibility
let raw4k = Array.zeroCreate<byte> (8 * 1024 * 1024)
let cap4k = expectBlkOk "ofMemory 4K blocks" (BlockCap.ofMemory raw4k 4096 BlockCap.fullRights)
expectPartOk "initGpt on 4K BlockCap" (DiskPart.initGpt cap4k) |> ignore
expectPartOk "createPartition on 4K BlockCap" (DiskPart.createPartition cap4k 1L 4L DiskPart.LinuxFs "DATA4K") |> ignore
let t4k = expectPartOk "validateGpt on 4K BlockCap" (DiskPart.validateGpt cap4k)
check "4K GPT partition round-trip" (t4k.Partitions.Length = 1 && t4k.Partitions.[0].Name = "DATA4K")

// ============================================================================
// 2. Real 72 MiB disk image: GPT + 64 MiB FAT32 ESP + nested files + LFN
//    Verified with sgdisk -v and fsck.fat -n
// ============================================================================
printfn "--- 72 MiB GPT + FAT32 ESP image ---"
let imgPath = "/tmp/rbt-disk-part-test.img"
let espPath = "/tmp/rbt-esp-slice.img"
let diskMiB = 72
let diskBytes = diskMiB * 1024 * 1024
let diskBuf = Array.zeroCreate<byte> diskBytes
let diskCap = expectBlkOk "ofMemory 72 MiB" (BlockCap.ofMemory diskBuf 512 BlockCap.fullRights)

expectPartOk "72M initGpt" (DiskPart.initGpt diskCap) |> ignore
let espSlot = expectPartOk "72M create 64M EFI" (DiskPart.createPartition diskCap 1L 64L DiskPart.EfiSystem "EFI System")
let tbl72 = expectPartOk "72M validateGpt" (DiskPart.validateGpt diskCap)
let espPart = tbl72.Partitions.[0]
let espSectors = espPart.LastLba - espPart.FirstLba + 1L
check "ESP slot 0, 64 MiB" (espSlot = 0 && espSectors = 64L * 2048L)

expectPartOk "format FAT32 ESP" (DiskPart.fat32Format diskCap espPart.FirstLba espSectors "RBTOS") |> ignore

let efiPayload = makePattern 1 6144      // multi-cluster 8.3 file
let ucodePayload1 = makePattern 2 2500   // LFN file
let ucodePayload2 = makePattern 3 1234   // overwrite test
let iwlPayload = makePattern 4 5000      // long multi-entry LFN file

expectPartOk "write /EFI/BOOT/BOOTX64.EFI" (DiskPart.fat32WriteFile diskCap espPart.FirstLba espSectors "/EFI/BOOT/BOOTX64.EFI" efiPayload) |> ignore
expectPartOk "write /firmware/test.ucode" (DiskPart.fat32WriteFile diskCap espPart.FirstLba espSectors "/firmware/test.ucode" ucodePayload1) |> ignore
expectPartOk "write /firmware/iwlwifi-8265-36.ucode" (DiskPart.fat32WriteFile diskCap espPart.FirstLba espSectors "/firmware/iwlwifi-8265-36.ucode" iwlPayload) |> ignore
expectPartOk "overwrite /firmware/test.ucode" (DiskPart.fat32WriteFile diskCap espPart.FirstLba espSectors "/firmware/test.ucode" ucodePayload2) |> ignore

let rEfi = expectPartOk "read BOOTX64.EFI" (DiskPart.fat32ReadFile diskCap espPart.FirstLba "/EFI/BOOT/BOOTX64.EFI")
let rTest = expectPartOk "read test.ucode" (DiskPart.fat32ReadFile diskCap espPart.FirstLba "/firmware/test.ucode")
let rIwl = expectPartOk "read iwlwifi-8265-36.ucode" (DiskPart.fat32ReadFile diskCap espPart.FirstLba "/firmware/iwlwifi-8265-36.ucode")

check "BOOTX64.EFI bytes match" (rEfi = efiPayload)
check "test.ucode overwrite bytes match" (rTest = ucodePayload2)
check "iwlwifi-8265-36.ucode bytes match" (rIwl = iwlPayload)

try
    File.WriteAllBytes(imgPath, diskBuf)
    let (sgCode, sgOut) = runTool "/usr/sbin/sgdisk" (sprintf "-v %s" imgPath)
    printfn "sgdisk -v (rc=%d): %s" sgCode (sgOut.Trim())
    check "sgdisk -v rc=0" (sgCode = 0)
    check "sgdisk -v No problems found" (sgOut.Contains("No problems found"))

    let espOffBytes = int (espPart.FirstLba * 512L)
    let espLenBytes = int (espSectors * 512L)
    let espSlice = Array.zeroCreate<byte> espLenBytes
    Array.Copy(diskBuf, espOffBytes, espSlice, 0, espLenBytes)
    File.WriteAllBytes(espPath, espSlice)

    let (fcCode, fcOut) = runTool "/usr/sbin/fsck.fat" (sprintf "-n %s" espPath)
    printfn "fsck.fat -n (rc=%d): %s" fcCode (fcOut.Trim())
    check "fsck.fat -n rc=0" (fcCode = 0)
finally
    if File.Exists(imgPath) then File.Delete(imgPath)
    if File.Exists(espPath) then File.Delete(espPath)

// ============================================================================
// 3. DiskAdmin/1 CapRpc security & end-to-end workflow tests
// ============================================================================
printfn "--- DiskAdmin/1 security & CapRpc ---"
let reg = DiskAdmin.createRegistry ()
let rootBuf = Array.zeroCreate<byte> (8 * 1024 * 1024)
let roBuf = Array.zeroCreate<byte> (8 * 1024 * 1024)
let rwBuf = Array.zeroCreate<byte> (72 * 1024 * 1024)

expectPartOk "register root NVMe" (DiskAdmin.ofMemoryDisk reg 0 DiskAdmin.KindNVMe rootBuf 512 false true) |> ignore
expectPartOk "register RO SDHCI" (DiskAdmin.ofMemoryDisk reg 1 DiskAdmin.KindSDHCI roBuf 512 true false) |> ignore
expectPartOk "register RW USB 72M" (DiskAdmin.ofMemoryDisk reg 2 DiskAdmin.KindUSB rwBuf 512 false false) |> ignore

let sessA = DiskAdmin.createSession reg
let sessB = DiskAdmin.createSession reg

// list_disks
let (listVal, _) = DiskAdmin.dispatchRVal sessA "list_disks" CapRpc.REmpty
match listVal with
| CapRpc.RText txt ->
    let lines = txt.Split('\n')
    check "list_disks 3 lines" (lines.Length = 3)
    check "list_disks NVMe root line" (lines.[0] = "0|NVMe|8|512|0|1|0|0")
    check "list_disks SDHCI ro line" (lines.[1] = "1|SDHCI|8|512|1|0|0|0")
    check "list_disks USB rw line" (lines.[2] = "2|USB|72|512|0|0|0|0")
| other ->
    failed <- failed + 1
    printfn "FAIL: list_disks got %A" other

// Security: root disk denied for RW open & all mutations
expectBlkErr "open_disk_rw root denied" BlockCap.Denied (DiskAdmin.openDiskRw sessA 0)
let (rRootOpen, _) = DiskAdmin.dispatchRVal sessA "open_disk_rw" (CapRpc.RWord 0L)
check "rpc open_disk_rw root RError 5" (rRootOpen = CapRpc.RError 5)
check "init_gpt root denied" (DiskAdmin.initGpt sessA 0 = DiskAdmin.ErrDenied)
check "create_partition root denied" (DiskAdmin.createPartitionSpec sessA "0|1|4|EFI|NO" = DiskAdmin.ErrDenied)

// Security: read-only disk denied for RW open & all mutations
expectBlkErr "open_disk_rw ro denied" BlockCap.ReadOnly (DiskAdmin.openDiskRw sessA 1)
let (rRoOpen, _) = DiskAdmin.dispatchRVal sessA "open_disk_rw" (CapRpc.RWord 1L)
check "rpc open_disk_rw ro RError 5" (rRoOpen = CapRpc.RError 5)
check "init_gpt ro denied" (DiskAdmin.initGpt sessA 1 = DiskAdmin.ErrDenied)

// Default RO view rejects writes
let roView = expectBlkOk "open_disk_ro rw disk" (DiskAdmin.openDiskRo sessA 2)
let blk = Array.zeroCreate<byte> 512
expectBlkOk "roView read ok" (BlockCap.readBlocks roView 0L 1 blk 0)
expectBlkErr "roView write rejected" BlockCap.ReadOnly (BlockCap.writeBlocks roView 0L 1 blk 0)

// End-to-end DiskAdmin/1 workflow: init_gpt -> create_partition -> format_fat32 -> inspect_disk -> delete_partition
let (initRes, _) = DiskAdmin.dispatchRVal sessA "init_gpt" (CapRpc.RWord 2L)
check "rpc init_gpt ok" (initRes = CapRpc.RWord 0L)

let (createRes, _) = DiskAdmin.dispatchRVal sessA "create_partition" (CapRpc.RText "2|1|64|EFI|ESP")
check "rpc create_partition slot 0" (createRes = CapRpc.RWord 0L)

let (fmtRes, _) = DiskAdmin.dispatchRVal sessA "format_fat32" (CapRpc.RText "2|0|RBTOS")
check "rpc format_fat32 ok" (fmtRes = CapRpc.RWord 0L)

let (inspRes, _) = DiskAdmin.dispatchRVal sessA "inspect_disk" (CapRpc.RWord 2L)
match inspRes with
| CapRpc.RText s ->
    check "inspect has DISK line" (s.Contains("DISK|2|USB|72|512|0|0|1|34|"))
    check "inspect has PART line" (s.Contains("PART|0|ESP|EFI|2048|133119|64"))
    check "inspect has FREE line" (s.Contains("FREE|133120|"))
| other ->
    failed <- failed + 1
    printfn "FAIL: inspect_disk got %A" other

// Revocation test: open RW handle in sessA, derive RO handle, revoke sessA
let rwHandleA = expectBlkOk "sessA open_disk_rw" (DiskAdmin.openDiskRw sessA 2)
let rwDerivedRoA = expectBlkOk "sessA attenuate RO" (BlockCap.attenuateReadOnly rwHandleA)
let rwHandleB = expectBlkOk "sessB open_disk_rw" (DiskAdmin.openDiskRw sessB 2)

expectBlkOk "rwHandleA read before revoke" (BlockCap.readBlocks rwHandleA 0L 1 blk 0)
DiskAdmin.revokeSession sessA
expectBlkErr "rwHandleA read revoked" BlockCap.Revoked (BlockCap.readBlocks rwHandleA 0L 1 blk 0)
expectBlkErr "rwHandleA write revoked" BlockCap.Revoked (BlockCap.writeBlocks rwHandleA 0L 1 blk 0)
expectBlkErr "rwDerivedRoA read revoked" BlockCap.Revoked (BlockCap.readBlocks rwDerivedRoA 0L 1 blk 0)
expectBlkErr "roView read revoked" BlockCap.Revoked (BlockCap.readBlocks roView 0L 1 blk 0)
expectBlkErr "sessA new open revoked" BlockCap.Revoked (DiskAdmin.openDiskRo sessA 2)
check "sessA list_disks denied" (DiskAdmin.listDisks sessA = Error 5)
// Session B remains unaffected!
expectBlkOk "sessB still live after sessA revoke" (BlockCap.readBlocks rwHandleB 0L 1 blk 0)

// Delete partition via sessB
let (delRes, _) = DiskAdmin.dispatchRVal sessB "delete_partition" (CapRpc.RText "2|0")
check "rpc delete_partition ok" (delRes = CapRpc.RWord 0L)
let (inspAfterDel, _) = DiskAdmin.dispatchRVal sessB "inspect_disk" (CapRpc.RWord 2L)
match inspAfterDel with
| CapRpc.RText s -> check "inspect after delete has no PART" (not (s.Contains("PART|")))
| other ->
    failed <- failed + 1
    printfn "FAIL: inspect after delete got %A" other

// Unknown method / bad arg type
let (unkRes, _) = DiskAdmin.dispatchRVal sessB "no_such_method" CapRpc.REmpty
check "unknown method RError 2" (unkRes = CapRpc.RError 2)
let (badTypeRes, _) = DiskAdmin.dispatchRVal sessB "init_gpt" (CapRpc.RText "bad")
check "bad arg type RError 3" (badTypeRes = CapRpc.RError 3)

printfn "=== test_disk_manager: %d passed, %d failed ===" passed failed
if failed > 0 then exit 1
