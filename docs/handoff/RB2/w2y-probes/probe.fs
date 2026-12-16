module CasProbe
type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()
[<CompilerIntrinsic("cpu_cmpxchg64")>]
let cpuCmpxchg64 (addr: int64) (expected: int64) (desired: int64) : int64 = 0L
[<CompilerIntrinsic("cpu_read_flags")>]
let cpuReadFlags () : int64 = 0L
let main (x: int64) : int64 = cpuCmpxchg64 x 1L 2L + (cpuReadFlags () &&& 2L)
