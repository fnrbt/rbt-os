// Track K: module globals (FSC_PERPROC_GLOBALS=1 puts them in the per-proc
// block at ctx[1024]; the same program must behave identically without it).
type Node = { V: int; Next: Node option }
let mutable gNode : Node option = None
let mutable gCount = 0
let gArr : int[] = Array.zeroCreate 8
let mutable gList : int list = []
let gConst = 42
let mutable gStr = "start"
// hook pattern (gpuDoFlush, J3's gtGuc*H): a closure in a mutable global,
// replaced at run time and called after collections
let mutable gHook : int -> int = fun x -> x
let mutable gHookCalls = 0

let push (v: int) =
    gNode <- Some { V = v; Next = gNode }
    gCount <- gCount + 1

let rec sumNodes (n: Node option) acc =
    match n with
    | Some x -> sumNodes x.Next (acc + x.V)
    | None -> acc

let mutable i = 0
while i < 2000 do
    push i
    gArr.[i % 8] <- gArr.[i % 8] + 1
    gList <- (i % 10) :: (if List.length gList > 20 then [] else gList)
    // garbage, to force collections while the globals hold the only refs
    let junk = Array.zeroCreate<int> 64
    junk.[0] <- i
    i <- i + 1
gStr <- gStr + "-end"
let bias = gCount
gHook <- (fun x -> gHookCalls <- gHookCalls + 1; x + bias)
let mutable j = 0
let mutable hookSum = 0
while j < 500 do
    let junk = Array.zeroCreate<int> 64
    junk.[1] <- j
    hookSum <- hookSum + gHook 1
    j <- j + 1

let s = sumNodes gNode 0
printfn "count %d sum %d arr0 %d const %d str %s hook %d/%d size %d" gCount s gArr.[0] gConst gStr hookSum gHookCalls (globalsSize ())
if gCount = 2000 && s = 1999000 && gArr.[0] = 250 && gConst = 42 && gStr = "start-end"
   && hookSum = 500 * 2001 && gHookCalls = 500 then 0 else 1
