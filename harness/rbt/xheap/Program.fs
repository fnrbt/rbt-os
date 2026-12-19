module Xheap

open System.Text.RegularExpressions
open Js.Native

let private options sources defines =
    { AotFrontDoor.defaultOptions sources "main" with
        EntryArgs = [5L]
        Defines = defines @ ["RBT"; "ADDR64"]
        HeapEntryCheck = "error" }

let private check sources =
    let reject define binding =
        let diagnostic =
            try
                AotFrontDoor.compile (options sources [define]) |> ignore
                "compile succeeded"
            with ex -> ex.Message
        let expected =
            @"(?m)^  heap-entry root Probe\.fs:\d+ \(main, argument of invoke\) reaches mutable module value "
            + Regex.Escape ("HeapProbe." + binding) + @" \(Probe\.fs:\d+\):"
        if not (Regex.IsMatch(diagnostic, expected)) then
            failwithf "FAIL: expected [<HeapEntry>] rejection for %s; got:\n%s" binding diagnostic
        printfn "PASS: [<HeapEntry>] rejects %s" binding

    let allow defines label expected =
        let config = options sources defines
        AotFrontDoor.compile config |> ignore
        let actual = AotFrontDoor.runNative config []
        if actual <> expected then failwithf "FAIL: %s returned %d, expected %d" label actual expected
        printfn "PASS: %s compiles and returns %d" label actual

    reject "HEAP_ARRAY" "sharedArray"
    reject "HEAP_RECORD" "sharedNode"
    allow ["HEAP_ARRAY"; "PER_PROC"] "per-proc array" 67L
    allow ["HEAP_RECORD"; "PER_PROC"] "per-proc record" 65L
    allow [] "shared scalar" 56L
    0

[<EntryPoint>]
let main argv =
    match Array.toList argv with
    | "--strict" :: define :: sources ->
        try
            AotFrontDoor.compile (options sources [define]) |> ignore
            0
        with ex ->
            eprintfn "rbtc: error: %s" ex.Message
            1
    | sources -> check sources
