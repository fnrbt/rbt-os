/// Managed compositor v1. The native closure entry takes one word and returns
/// one word. IDs are local to this display, never references to host windows.
module CompositWire

let capacity = 8

[<Literal>]
let Map = 1
[<Literal>]
let Remove = 2
[<Literal>]
let Raise = 3
[<Literal>]
let Focus = 4
[<Literal>]
let Focused = 5
[<Literal>]
let SelectWorkspace = 6
[<Literal>]
let MoveToWorkspace = 7
[<Literal>]
let Workspace = 8
[<Literal>]
let IsVisible = 9
[<Literal>]
let Count = 10
[<Literal>]
let Item = 11
[<Literal>]
let Replacement = 12
[<Literal>]
let Collect = 13
[<Literal>]
let Place = 14
[<Literal>]
let WorkspaceOf = 15

// The first argument can be -1 (background focus). The second carries
// a destination workspace or a mask of surfaces eligible for focus/input.
let request (op: int) (arg: int) (extra: int) =
    (int64 op <<< 56) ||| ((int64 extra &&& 0xFFFFFFL) <<< 32) ||| (int64 arg &&& 0xFFFFFFFFL)
