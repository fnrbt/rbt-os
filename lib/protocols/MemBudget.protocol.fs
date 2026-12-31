module MemBudget

open Wire

// OS-wide cross-process contract for hierarchical MemBudgetCap, MemRegionCap,
// and generic MemoryPressure notifications (shared by native apps, caches,
// GPU buffers, Ring-3 address spaces, VMMs, virtio-balloon, and virtio-mem).
// Rights mask bits match MemRegionCap:
//   1 = Read, 2 = Write, 4 = MapGuest, 8 = GpuImport, 16 = Revocable.
// Pressure levels:
//   0 = Normal, 1 = Moderate, 2 = Critical, 3 = ReclaimTarget.

type RegionSpec = {
    OffsetBytes: int64
    LengthBytes: int64
    RightsMask: int
    Generation: int64
}

type PressureNotice = {
    Level: int
    CurrentBytes: int64
    MaxBytes: int64
    RequestedReclaimBytes: int64
}

[<Protocol>]
type Request =
    | [<WireId(1)>] QueryBudget
    | [<WireId(2)>] AllocRegion of lengthBytes: int64 * rightsMask: int
    | [<WireId(3)>] ReturnRegion of generation: int64
    | [<WireId(4)>] AttenuateBudget of subMinBytes: int64 * subMaxBytes: int64
    | [<WireId(5)>] SubscribePressure of notifyPort: Channel<unit>
    | [<WireId(6)>] SliceRegion of generation: int64 * offsetBytes: int64 * lengthBytes: int64
    | [<WireId(7)>] AttenuateRights of generation: int64 * rightsMask: int
    | [<WireId(8)>] DeriveRevocable of generation: int64
    | [<WireId(9)>] RevokeRegion of generation: int64

[<Protocol>]
type Response =
    | [<WireId(1)>] BudgetStatus of minBytes: int64 * maxBytes: int64 * currentBytes: int64
    | [<WireId(2)>] RegionGranted of spec: RegionSpec * backing: SharedBuffer
    | [<WireId(3)>] ChildBudgetGranted of port: Channel<unit>
    | [<WireId(4)>] Subscribed of subscriptionId: int64
    | [<WireId(5)>] Ack
    | [<WireId(6)>] Denied of status: int

[<Protocol>]
type Event =
    | [<WireId(1)>] Pressure of notice: PressureNotice
    | [<WireId(2)>] RegionRevoked of generation: int64
