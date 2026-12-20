module Managed.Policy

open Managed.Api

let main (slot: int64) (key: int64) =
    let transform (input: byte[]) =
        let output = Array.zeroCreate<byte> input.Length
        // Caller frames, closure captures and these two arrays all move here.
        collect () |> ignore
        for i = 0 to input.Length - 1 do
            output.[i] <- input.[i]
        // Read a permanent string from this RBO's literal range after GC.
        output.[0] <- output.[0] ^^^ byte "5Z".[int key]
        output
    publishPolicy slot transform
    collect ()
