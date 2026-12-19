#if !RBT_CORPUS
#load "output.fs" "arith.fsx" "array.fsx" "conv.fsx" "divrem.fsx" "narrow.fsx" "shift.fsx"
#endif

let main (start: int64) =
    let endPtr = start |> Arith.run |> Array.run |> Conv.run |> Divrem.run |> Narrow.run |> Shift.run
    (endPtr - start) / 8L

#if !RBT_CORPUS
printfn "result %d" (main 0L)
#endif
