// expect: call to safepoint/allocating builtin 'str_concat'
module NoAllocProbe

[<NoAlloc>]
let f (s: string) = (s + "!").Length

let main (_: int64) = int64 (f "a")
