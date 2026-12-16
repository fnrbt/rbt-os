module NaProbe
type NoAllocAttribute() =
    inherit System.Attribute()
let mutable keep : int[] = [||]
[<NoAlloc>]
let f (x: int) : int =
    keep <- [| x; 2 |]
    keep.Length
let main (x: int64) : int64 = int64 (f (int x))
