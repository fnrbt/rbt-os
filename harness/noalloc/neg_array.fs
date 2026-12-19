// expect: call to safepoint/allocating builtin 'fsharp_array_alloc_raw'
module NoAllocProbe

[<NoAlloc>]
let f (n: int) =
    let a = Array.create n 0
    a.Length

let main (x: int64) = int64 (f (int x))
