// Compiled into each guest independently. Only these typed root slots cross modules;
// their contents, including the imported closures, move with the executing heap.
module Managed.Api

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("root_set")>]
let publish (slot: int64) (f: int64 -> int64) : unit = ()

[<CompilerIntrinsic("root_get")>]
let library (slot: int64) : (int64 -> int64) = failwith "RBT intrinsic"

[<CompilerIntrinsic("root_set")>]
let publishPolicy (slot: int64) (f: byte[] -> byte[]) : unit = ()

[<CompilerIntrinsic("root_get")>]
let policy (slot: int64) : (byte[] -> byte[]) = failwith "RBT intrinsic"

[<CompilerIntrinsic("gc_collect")>]
let collect () : int64 = 0L
