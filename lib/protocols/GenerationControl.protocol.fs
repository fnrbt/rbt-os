module GenerationControl

open Wire

// Atomic OS generation and update lifecycle plane for Settings: enumerate
// installed generations, check/stage updates, arm a trial boot, confirm a
// healthy boot, or roll back to the previous generation.

[<RequireQualifiedAccess>]
type GenerationState =
    | Inactive
    | Active
    | TrialPending
    | Staged
    | RolledBack

[<RequireQualifiedAccess>]
type UpdateStatus =
    | UpToDate
    | Available
    | Downloading
    | Staged
    | Failed

[<RequireQualifiedAccess>]
type GenError =
    | Ok
    | NotFound
    | Busy
    | VerifyFailed
    | NoRollback
    | Denied

type GenerationEntry =
    { GenerationId: int
      State: GenerationState
      BuiltUnixSec: int64
      SizeKiB: int
      BootCount: uint16 }

[<Protocol>]
type Request =
    | [<WireId(1)>] ListGenerations
    | [<WireId(2)>] CheckUpdate
    | [<WireId(3)>] StageUpdate of generationId: int
    | [<WireId(4)>] ArmTrial of generationId: int
    | [<WireId(5)>] Confirm
    | [<WireId(6)>] Rollback

[<Protocol>]
type Response =
    | [<WireId(1)>] Entry of index: int * total: int * info: GenerationEntry * label: SharedBuffer
    | [<WireId(2)>] UpdateInfo of status: UpdateStatus * targetGenId: int * downloadKiB: int * progressPermille: uint16
    | [<WireId(3)>] Ack of status: GenError
