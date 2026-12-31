module Memory

open Wire

// Hardware-agnostic attenuable memory capability contract — uniform across
// applications, caches, GPU surfaces, Ring-3 sections, and VMM/balloon/
// virtio-mem/pmem guests.
//
// Pipeline boundary:
//   - `IMemBudget` / `BudgetRequest` / `BudgetResponse` form the hierarchical
//     quota and memory-pressure tree (allocation, return, sub-budget carving,
//     and cooperative reclaim/balloon hints).
//   - `IMemRegion` / `RegionRequest` / `RegionResponse` act strictly on one
//     already-granted off-heap region (sub-range slicing, rights narrowing,
//     revocable sub-delegation, and revocation) with zero allocation authority.

[<RequireQualifiedAccess>]
type AccessRights =
    | ReadOnly
    | ReadWrite
    | ReadExec
    | WriteOnly

[<RequireQualifiedAccess>]
type CacheAttr =
    | WriteBack
    | WriteCombining
    | Uncached

[<RequireQualifiedAccess>]
type PressureLevel =
    | Nominal
    | Moderate
    | High
    | Critical

[<RequireQualifiedAccess>]
type MemoryError =
    | Ok
    | OutOfBudget
    | OutOfMemory
    | Denied
    | OutOfBounds
    | Revoked
    | InvalidAlignment

type RegionInfo =
    { Bytes: int64
      Rights: AccessRights
      Cache: CacheAttr
      Revocable: bool }

type BudgetStats =
    { LimitBytes: int64
      UsedBytes: int64
      ChildBudgets: int
      Pressure: PressureLevel }

// Region plane: attenuable authority over a single off-heap memory region.
[<Capability>]
type IMemRegion =
    [<WireId(1)>]
    abstract member Revoke: unit -> unit

[<Protocol>]
type RegionRequest =
    | [<WireId(1)>] Inspect
    | [<WireId(2)>] SliceRegion of offset: int64 * length: int64
    | [<WireId(3)>] AttenuateRights of rights: AccessRights
    | [<WireId(4)>] DeriveRevocable
    | [<WireId(5)>] Revoke

[<Protocol>]
type RegionResponse =
    | [<WireId(1)>] Info of info: RegionInfo
    | [<WireId(2)>] Derived of bytes: int64 * rights: AccessRights * region: Channel<IMemRegion>
    | [<WireId(3)>] Buffer of bytes: int64 * rights: AccessRights * data: SharedBuffer
    | [<WireId(4)>] Ack of status: MemoryError

// Budget plane: quota allocation, cooperative reclaim, and sub-budget carving.
[<Capability>]
type IMemBudget =
    [<WireId(1)>]
    abstract member PressureHint: level: PressureLevel * reclaimBytes: int64 -> unit

[<Protocol>]
type BudgetRequest =
    | [<WireId(1)>] InspectBudget
    | [<WireId(2)>] AllocRegion of bytes: int64 * rights: AccessRights * cache: CacheAttr
    | [<WireId(3)>] ReturnRegion of region: SharedBuffer
    | [<WireId(4)>] AttenuateBudget of limitBytes: int64 * maxChildren: int
    | [<WireId(5)>] PressureHint of level: PressureLevel * reclaimBytes: int64

[<Protocol>]
type BudgetResponse =
    | [<WireId(1)>] Stats of stats: BudgetStats
    | [<WireId(2)>] Allocated of bytes: int64 * rights: AccessRights * data: SharedBuffer
    | [<WireId(3)>] AllocatedRegion of bytes: int64 * rights: AccessRights * region: Channel<IMemRegion>
    | [<WireId(4)>] ChildBudget of limitBytes: int64 * budget: Channel<IMemBudget>
    | [<WireId(5)>] Ack of status: MemoryError
