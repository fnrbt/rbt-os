module Firmware

open Wire

[<Protocol>]
type Request =
    | [<WireId(1)>] Load of deadline: int64 * name: SharedBuffer

[<Protocol>]
type Response =
    | [<WireId(1)>] Loaded of contents: SharedBuffer
    | [<WireId(2)>] Failed of status: int
