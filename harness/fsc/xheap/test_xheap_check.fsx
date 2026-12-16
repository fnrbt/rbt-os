// FSC_XHEAP=1: storing a pointer into the current (collecting) heap into a
// module-level mutable is reported via the program's xheapCheck. Run by
// harness/fsc/xheap.sh with and without FSC_XHEAP=1.
type Node = { V: int; Next: Node option }
let mutable hits = 0
let mutable lastName = ""
let xheapCheck (addr: int) (name: string) =
    hits <- hits + 1
    lastName <- name
let mutable gNode : Node option = None
let mutable gArr : int[] = [||]
let mutable gCount = 0
gCount <- 5                                   // int: never checked
gNode <- Some { V = 1; Next = None }          // own-heap object: hit
gArr <- Array.create 4 7                      // own-heap array: hit
let h1 = hits
ctxWrite64 160 1                              // non-collecting context (like PID 0)
gNode <- Some { V = 2; Next = gNode }         // no hit while GcActive = 1
ctxWrite64 160 0
printfn "hits %d %d %s" h1 hits (if hits > 0 then lastName else "-")
0
