module Volume

open Wire

// Storage volume management plane (`VolumeControl`) for Settings and file
// managers: enumerate volumes, query free space, mount, and safely eject
// (atomically revoking all delegated VfsScope capabilities on that volume).
// Never exposes raw block devices or bypasses VFS scoping.

[<RequireQualifiedAccess>]
type FsKind =
    | Unknown
    | Jfs
    | Fat32
    | ExFat
    | Iso9660
    | VirtioFs
    | Ntfs

[<RequireQualifiedAccess>]
type MountState =
    | Detached
    | Mounted
    | ReadOnly
    | Ejecting

[<RequireQualifiedAccess>]
type VolumeError =
    | Ok
    | NotFound
    | Busy
    | Denied
    | HardwareFault

type VolumeInfo =
    { VolumeId: int
      Fs: FsKind
      State: MountState
      TotalMiB: int
      FreeMiB: int
      Removable: bool
      Encrypted: bool }

[<Protocol>]
type ControlRequest =
    | [<WireId(1)>] ListVolumes
    | [<WireId(2)>] QuerySpace of volumeId: int
    | [<WireId(3)>] Mount of volumeId: int * readOnly: bool
    | [<WireId(4)>] Eject of volumeId: int

[<Protocol>]
type ControlResponse =
    | [<WireId(1)>] Entry of index: int * total: int * info: VolumeInfo * label: SharedBuffer
    | [<WireId(2)>] Space of volumeId: int * totalMiB: int * freeMiB: int
    | [<WireId(3)>] StateChanged of volumeId: int * state: MountState
    | [<WireId(4)>] Ack of status: VolumeError
