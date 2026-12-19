[<Measure>] type kva
let half (x: int64<'u>) : int64<'u> = x / 2L
let main (_: int) =
    if half 10L<kva> = 5L<kva> then 0 else 1
