module Cpu

open Wire

// Control of one CPU grant. Authority is scoped to the endpoint: requests act
// only on the grant behind it and name no other. The provider selects the
// approved image that Start runs; the client cannot supply or choose one.
//
// Three separate quantities: `budgetUs` bounds aggregate charged time, summed
// over everything running under the grant; `slots` bounds concurrency; `vcpus`
// reports assigned virtual CPUs. None of them implies another.
[<Protocol>]
type Request =
    | [<WireId(1)>] Start
    | [<WireId(2)>] Inspect
    | [<WireId(3)>] Quiesce
    | [<WireId(4)>] Carve of pages: int * slots: int * children: int * budgetUs: int64

[<Protocol>]
type Response =
    | [<WireId(1)>] Started
    | [<WireId(2)>] Status of running: int * cycles: int64 * remainingUs: int64 * slots: int * vcpus: int
    | [<WireId(3)>] Retired of cycles: int64
    | [<WireId(4)>] Denied
    | [<WireId(5)>] Granted of port: Channel<unit>
