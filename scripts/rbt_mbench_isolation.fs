module RbtMbenchIsolation

// Unlike phase 9's private closures, these two roots try to put a worker
// closure in unmarked module state and call an unmarked boot-heap closure.
#if !MB_UNSAFE
[<PerProc>]
#endif
let mutable mbStore : unit -> int = fun () -> 0
#if !MB_UNSAFE
[<PerProc>]
#endif
let mutable mbCall : unit -> int = fun () -> 1
let mutable mbResult = 0

let enter n ([<HeapEntry>] run: int -> unit) = run n

let main (boot: int64) : int64 =
    mbCall <- fun () -> int boot + 1
    enter 3 (fun n -> mbStore <- fun () -> n + 1)
    enter 5 (fun n -> mbResult <- mbCall () + n)
    int64 (mbResult + mbStore ())
