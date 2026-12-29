/// Surface slots are display-local; a token is not proof of lane ownership.
module LeaseWire

// Allocate returns a slot or -1. Token takes a slot (extra=0), or validates
// a token and returns its slot (extra=1). Release takes an internal slot.
[<Literal>]
let Allocate = 27
[<Literal>]
let Token = 28
[<Literal>]
let Release = 29

[<Literal>]
let SlotBits = 3

let slot (token: int) = token &&& ((1 <<< SlotBits) - 1)
