// Test nested let rec with closure parameter (dirFold pattern)
// Inner let rec captures and calls a closure from outer scope

let dirFold (rd: int -> int) (start: int) (init: int) (f: int -> int -> int) =
    let rec walkClusters clus acc =
        if clus <= 0 then acc
        else
            let data = rd clus
            let rec scanEntries off acc2 =
                if off >= 3 then
                    walkClusters (clus - 1) acc2
                else
                    let acc3 = f acc2 (data + off)
                    scanEntries (off + 1) acc3
            scanEntries 0 acc
    walkClusters start init

let myRd (x: int) = x * 100
let result = dirFold myRd 3 0 (fun acc v -> acc + v)
printfn "%d" result
