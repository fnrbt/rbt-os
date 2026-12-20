module Managed.Library

open Managed.Api
open Rbt.Stdlib

// Must be a heap cell captured by this instance, never a shared scalar static.
let mutable calls = 0L

let main (slot: int64) =
    let convert (value: int64) =
        calls <- calls + 1L
        let bytes = Array.zeroCreate<byte> 4
        if BitConverter.TryWriteBytes(bytes, int value) then
            let transform = policy 2L
            let reply = transform bytes
            // Both the argument and returned array must survive a second collection.
            collect () |> ignore
            let before = BitConverter.ToInt32(bytes, 0)
            let after = BitConverter.ToInt32(reply, 0)
            (calls <<< 32) + int64 (after - before)
        else -1L
    publish slot convert
    collect ()
