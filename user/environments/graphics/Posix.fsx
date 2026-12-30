// Runs the POSIX SDK consumer against native images whose submissions reach a physical GPU.
#load "Native.fsx"
#load "../posix/graphics/Cases.fsx"

open System.IO

let run (out: string) =
    Native.run (Path.Combine(out, "librbt_posix.so.1")) ignore (fun library ->
        Native.withPages library (fun () -> Cases.run out))

let status =
    try
        match fsi.CommandLineArgs with
        | [| _; out |] -> run (Path.GetFullPath out)
        | _ -> failwith "usage: Posix.fsx OUT"
        0
    with error ->
        eprintfn "FAIL: %O" error
        1

exit status
