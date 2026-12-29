/// One generation counter per display slot. Positive means live, zero means
/// unused, negative remembers the last released generation. Never wrap: a
/// stale token must not become valid again, even on its original lane.
module SurfaceLease

open LeaseWire

[<Literal>]
let private LastGeneration = 0x10000000

let create capacity = Array.zeroCreate<int> (min capacity (1 <<< SlotBits))

let private allocate (slots: int[]) =
    let mutable sid = 0
    while sid < slots.Length && (slots.[sid] > 0 || slots.[sid] = -LastGeneration) do
        sid <- sid + 1
    if sid = slots.Length then -1L
    else
        slots.[sid] <- 1 - slots.[sid]
        int64 sid

let private live (slots: int[]) sid = sid >= 0 && sid < slots.Length && slots.[sid] > 0

let dispatch (slots: int[]) op arg extra =
    match op with
    | Allocate -> allocate slots
    | Token when extra = 0 && live slots arg ->
        int64 (((slots.[arg] - 1) <<< SlotBits) ||| arg)
    | Token when extra = 1 && arg >= 0 ->
        let sid = slot arg
        if live slots sid && slots.[sid] - 1 = (arg >>> SlotBits) then int64 sid else -1L
    | Release when live slots arg ->
        slots.[arg] <- -slots.[arg]
        1L
    | _ -> -1L
