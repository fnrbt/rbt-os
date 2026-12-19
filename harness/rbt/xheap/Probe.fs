module HeapProbe

#if HEAP_ARRAY
#if PER_PROC
[<PerProc>]
#endif
let mutable sharedArray = [|0|]
let store n = sharedArray <- [|n; n + 1|]
let read () = sharedArray.[0] * 10 + sharedArray.[1]
#else
#if HEAP_RECORD
type Node = { Value: int; Next: Node option }
#if PER_PROC
[<PerProc>]
#endif
let mutable sharedNode : Node option = None
let store n = sharedNode <- Some { Value = n; Next = sharedNode }
let read () =
    match sharedNode with
    | Some { Value = x; Next = Some prev } -> x * 10 + prev.Value
    | _ -> -1
#else
let mutable sharedScalar = 0
let store n = sharedScalar <- sharedScalar * 10 + n
let read () = sharedScalar
#endif
#endif

let invoke n ([<HeapEntry>] entry: int -> unit) = entry n

let main (x: int64) =
    invoke (int x) (fun n -> store n; store (n + 1))
    int64 (read ())
