// expect: call to safepoint/allocating builtin 'fsharp_int64_to_string'
module NoAllocProbe

[<NoAlloc>]
let f (x: int) = (sprintf "%d" x).Length

let main (x: int64) = int64 (f (int x))
