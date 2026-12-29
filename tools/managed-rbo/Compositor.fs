module Managed.Compositor

open Managed.Api

// The only strong root is the entry closure. All window, workspace and
// placement state is allocated anew in the caller's moving heap.
let main (slot: int64) =
    let server = CompositDispatch.create CompositWire.capacity
    let shell = Managed.Desktop.create ()
    let run word =
        let op = int (uint64 word >>> 56)
        if word = CompositWire.request CompositWire.Collect 0 0 then collect ()
        elif op >= ShellWire.Start && op < CompositWire.SeatBase then shell word
        else server word
    publish slot run
    collect ()
