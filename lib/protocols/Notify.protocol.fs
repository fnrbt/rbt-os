module Notify

open Wire

// Desktop notifications split cleanly by authority:
//   - `PostRequest` / `PostResponse` (`NotifyPost`): write-only posting for an
//     application; cannot list, read, or dismiss other applications' alerts.
//   - `ControlRequest` / `ControlResponse` (`NotifyControl`): Notification
//     center and Settings ONLY (Do-Not-Disturb, list, dismiss, clear).

[<RequireQualifiedAccess>]
type Urgency =
    | Low
    | Normal
    | Critical

[<RequireQualifiedAccess>]
type NotifyError =
    | Ok
    | RateLimited
    | NotFound
    | Denied

// App-facing write-only posting plane.
[<Protocol>]
type PostRequest =
    | [<WireId(1)>] Post of tag: int * urgency: Urgency * ttlSec: uint16 * bodyLen: int * body: SharedBuffer
    | [<WireId(2)>] Withdraw of tag: int

[<Protocol>]
type PostResponse =
    | [<WireId(1)>] Posted of notifyId: int64
    | [<WireId(2)>] ActionInvoked of notifyId: int64 * actionId: byte
    | [<WireId(3)>] Dismissed of notifyId: int64
    | [<WireId(4)>] Ack of status: NotifyError

// Notification center & Settings control plane ONLY.
[<Protocol>]
type ControlRequest =
    | [<WireId(1)>] SetDoNotDisturb of enabled: bool
    | [<WireId(2)>] ListActive
    | [<WireId(3)>] Dismiss of notifyId: int64
    | [<WireId(4)>] ClearAll

[<Protocol>]
type ControlResponse =
    | [<WireId(1)>] Entry of index: int * total: int * notifyId: int64 * urgency: Urgency * bodyLen: int * body: SharedBuffer
    | [<WireId(2)>] DndChanged of enabled: bool
    | [<WireId(3)>] Ack of status: NotifyError
