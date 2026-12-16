module NaProbe3
type NoAllocAttribute() =
    inherit System.Attribute()
let mutable keep : int[] = [||]
[<NoAlloc>]
let bad2 (x: int) = keep <- [| x; 2 |]
let main (x: int64) : int64 =
    bad2 1
    0L
