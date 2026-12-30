// Records the Mesa reference frames. Run through sdk.sh.
#load "Cases.fsx"

match fsi.CommandLineArgs with
| [| _; out |] -> Cases.mesa out
| _ -> failwith "usage: Mesa.fsx OUT"
