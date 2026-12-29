module EnvManagedMemory

open Units
open Rt

/// The most pages a managed process with these sizes can hold: heap window,
/// its page tables and the stack. 0 when either size is invalid.
let requiredPages (heap: HeapSize) (stackBytes: int64<bytes>) : int =
    rtSpawnPageCost heap stackBytes

/// Charge a managed process to `root` before spawning it. None when a size is
/// invalid or the root cannot cover the cost. The result releases the charge.
///
/// The owner must keep the release function until the process has retired
/// (rtProcRetired), not merely been cancelled: its pages stay in use until
/// then. If the spawn fails there is nothing to retire, so release at once.
let reserve (root: Launch.Root) (heap: HeapSize) (stackBytes: int64<bytes>) : (unit -> unit) option =
    let pages = requiredPages heap stackBytes
    if pages <= 0 then None else Launch.reservePages root pages
