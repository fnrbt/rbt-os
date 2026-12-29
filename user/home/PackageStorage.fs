module PackageStorage

// Shared with the host image provisioner. The store occupies the whole
// partition; sizes are in BlockLease's 4 KiB logical blocks.
[<Literal>]
let PartitionName = "FSCPKG-BLOCKS"

[<Literal>]
let PaddingMiB = 1L

// 64 MiB.
[<Literal>]
let PackagePoolBlocks = 16384

[<Literal>]
let MaxPackages = 128

// RBT-CAS on version 2 installed disks: 1536 MiB, shared by both slots.
[<Literal>]
let CasPoolBlocks = 393216

[<Literal>]
let CasMaxPackages = 1024

/// Never formats: a blank, damaged or wrongly sized store is an error.
let mountPackageStore (backend: BlockLease.BlockBackend) =
    if backend.TotalBlocks <> int64 PackagePoolBlocks then
        Packages.Err (Packages.Lease BlockLease.InvalidArg)
    else Packages.mountStore backend

#if !HOST_TEST
// GPT type 5E0C7A31-6D2F-4C83-9A17-3B64F1D20E5C in on-disk byte order.
let isStore (pi: int) : bool =
    partMatchesGpt pi PartitionName 0x5E0C7A31 0x4C836D2F 0x643B179A 0x5C0ED2F1

/// Raw 4 KiB blocks of one installed-disk partition, by 1-based GPT entry:
/// 2 RBT-BOOT, 3 RBT-A, 4 RBT-B, 5 FSCPKG-BLOCKS, 7 FSCPKG-BLOCKS-B; on version 2
/// disks, 5 is RBT-STATE and 7 is RBT-CAS (TotalBlocks tells 7 apart). The ESP
/// and the app store are never granted here. None unless opt/fsc/boot-key is
/// set and the whole disk is valid. The caller must call the close function.
let openInstalled (index: int) : (BlockLease.BlockBackend * (unit -> unit)) option =
    if index = 2 || index = 3 || index = 4 || index = 5 || index = 7 then BlockDevices.openInstalled index
    else None

/// The caller owns the store and must call the returned close function once
/// finished with it. None means no usable partition; nothing is formatted.
/// Dedicated disks only: always None in installed mode.
let openStore () : (Packages.PackageStore * (unit -> unit)) option =
    if not (partWaitScan (deadlineInMs 10000L<ms>)) then None
    else
        cpuMfence ()
        match BlockDevices.openDedicated isStore (PaddingMiB <<< 20) (int64 PackagePoolBlocks) with
        | None -> None
        | Some (backend, close) ->
            match mountPackageStore backend with
            | Packages.Ok store ->
                putS "[PACKAGES] store ready (persistent FSCPKG-BLOCKS)\n"
                Some (store, close)
            | Packages.Err _ ->
                close ()
                putS "[PACKAGES] FSCPKG-BLOCKS is not a valid store; left unchanged\n"
                None
#endif
