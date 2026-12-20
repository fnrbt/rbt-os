module Editor.History

/// A bounded sequence with a cursor between entries. Inserting replaces the
/// forward branch. The oldest entry is evicted only when storage is full.
type History<'T> = private {
    Slots: 'T option[]
    mutable Past: int
    mutable Future: int
    mutable Next: int
}

let create capacity =
    if capacity < 1 then invalidArg "capacity" "Expected positive capacity"
    { Slots = Array.create capacity None; Past = 0; Future = 0; Next = 0 }

let push h item =
    let capacity = h.Slots.Length
    // Drop garbage collector roots for discarded entries, not just the count.
    for i = 1 to h.Future - 1 do
        h.Slots.[(h.Next + i) % capacity] <- None
    h.Slots.[h.Next] <- Some item
    h.Next <- (h.Next + 1) % capacity
    h.Future <- 0
    h.Past <- min capacity (h.Past + 1)

let tryBack h =
    if h.Past = 0 then None
    else
        h.Next <- (h.Next + h.Slots.Length - 1) % h.Slots.Length
        h.Past <- h.Past - 1
        h.Future <- h.Future + 1
        h.Slots.[h.Next]

let tryForward h =
    if h.Future = 0 then None
    else
        let item = h.Slots.[h.Next]
        h.Next <- (h.Next + 1) % h.Slots.Length
        h.Past <- h.Past + 1
        h.Future <- h.Future - 1
        item
