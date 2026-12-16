// must fail: [<Shared>] on a reference type
[<Shared>]
let mutable sharedArr : int[] = [||]
printfn "%d" sharedArr.Length
0
