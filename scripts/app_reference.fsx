#load "../harness/probes/app_probe.fs"

open System.IO

let prefix = "[APP-PROBE] layout "
let actual =
    File.ReadLines fsi.CommandLineArgs.[1]
    |> Seq.filter (fun line -> line.StartsWith prefix)
    |> Seq.toList
let expected =
    [20; 32; 20]
    |> List.map (fun width -> sprintf "%s%d %d" prefix width (AppProbe.reference width))
if actual <> expected then failwithf "RBT layouts %A differ from .NET %A" actual expected
printfn "PASS: RBT layouts match .NET before and after restart: %A" actual
