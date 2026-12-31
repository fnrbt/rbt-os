module Compartment

open Wire

// Compartment and VM lifecycle/budget control (`CompartmentControl`) for
// Settings and Machines: list isolated apps/services/VMs, adjust memory/CPU
// budgets, and start/pause/resume/stop compartments without gaining access
// to their private memory, storage, or display surfaces.

[<RequireQualifiedAccess>]
type CompartmentKind =
    | App
    | Service
    | LinuxVm
    | WindowsVm
    | AndroidVm

[<RequireQualifiedAccess>]
type RunState =
    | Stopped
    | Starting
    | Running
    | Paused
    | Stopping

[<RequireQualifiedAccess>]
type CompartmentError =
    | Ok
    | NotFound
    | InvalidState
    | OutOfBudget
    | Denied

type CompartmentInfo =
    { Id: int
      Kind: CompartmentKind
      State: RunState
      MemLimitMiB: int
      MemUsedMiB: int
      CpuShares: uint16
      Vcpus: byte }

[<Protocol>]
type ControlRequest =
    | [<WireId(1)>] ListCompartments
    | [<WireId(2)>] Start of id: int
    | [<WireId(3)>] Pause of id: int
    | [<WireId(4)>] Resume of id: int
    | [<WireId(5)>] Stop of id: int
    | [<WireId(6)>] SetBudget of id: int * memLimitMiB: int * cpuShares: uint16

[<Protocol>]
type ControlResponse =
    | [<WireId(1)>] Entry of index: int * total: int * info: CompartmentInfo * label: SharedBuffer
    | [<WireId(2)>] StateChanged of id: int * state: RunState
    | [<WireId(3)>] Ack of status: CompartmentError
