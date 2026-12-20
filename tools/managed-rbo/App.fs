module Managed.App

open Managed.Api

let main (slot: int64) =
    let run (x: int64) =
        // Keep a caller object live across the allocating imported call.
        let saved = [| x |]
        let convert = library 1L
        let result = convert x
        collect () |> ignore
        result + saved.[0]
    publish slot run
    collect ()
