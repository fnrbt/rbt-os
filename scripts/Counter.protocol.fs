module Counter

open Wire

type Delta = { Amount: int64; Enabled: bool }

[<Capability>]
type ICounter =
    [<WireId(8)>]
    abstract member Apply : change: Delta -> unit
    [<WireId(3); RequestReply>]
    abstract member Read : unit -> int64
    [<RequestReply; WireId(11)>]
    abstract member Scale : numerator: int * denominator: int -> int64

[<Protocol>]
type Event =
    | [<WireId(5)>] Bound of token: uint32 * port: Channel<ICounter>
    | [<WireId(2)>] Changed of value: Delta * source: byte * data: SharedBuffer
    | [<WireId(9)>] Range of int16 * uint16 * uint64
    | Closed
