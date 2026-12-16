module NaProbe2
type NoAllocAttribute() =
    inherit System.Attribute()
[<NoAlloc>]
let f (x: int) : int =
    let digits = [| 48; 49; 50; 51; 52; 53; 54; 55; 56; 57; 97; 98; 99; 100; 101; 102 |]
    digits.[x &&& 15]
let main (x: int64) : int64 = int64 (f (int x))
