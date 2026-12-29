module ScopedBlock

open Wire

// Block access scoped to one fixed-capacity view. Every Data or Write carries
// one 4096-byte snapshot of a single block; `index` is relative to the view.
[<Protocol>]
type Request =
    | [<WireId(1)>] Capacity
    | [<WireId(2)>] Read of index: int
    | [<WireId(3)>] Write of index: int * data: SharedBuffer
    | [<WireId(4)>] Flush

[<Protocol>]
type Response =
    | [<WireId(1)>] Size of blocks: int
    | [<WireId(2)>] Data of data: SharedBuffer
    | [<WireId(3)>] Done
    | [<WireId(4)>] Failed of status: int
