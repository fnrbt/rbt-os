module Device

open Wire

// Offsets are relative to the granted device's register or scalar window,
// never an address. A nonzero Result status is a refusal or a failure.
[<Protocol>]
type Message =
    | [<WireId(1)>] Read32 of offset: int
    | [<WireId(2)>] Write32 of offset: int * value: int
    | [<WireId(3)>] Put of offset: int * value: int
    | [<WireId(4)>] Get of offset: int
    | [<WireId(5)>] Transfer of offset: int * size: int
    | [<WireId(6)>] Result of status: int * value: int
