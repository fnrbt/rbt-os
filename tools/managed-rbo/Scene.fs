module Managed.Scene

open Managed.Api
open Wisp

// Only the published closure is rooted. Its table and the retained XRGB
// rasters move with this heap; neither a VM address nor a callback is stored.
let main (slot: int64) =
    let empty = Array.zeroCreate<int> 0
    let drawings = Array.create 8 empty
    let handles = Array.zeroCreate<int64> drawings.Length
    let mutable next = 1L
    let create scale level =
        let mutable i = 0
        while i < handles.Length && handles.[i] <> 0L do i <- i + 1
        // Tickets are local to this VM lifetime. Never wrap at slot reuse.
        if i = handles.Length || next > 0x7FFFFFFFL then -1L
        else
            let side = Checkbox.side scale
            let pixels = Array.create (side * side) 0x192333
            Widget.paint scale level (fun x y color -> pixels.[y * side + x] <- color)
            let ticket = next
            next <- next + 1L
            drawings.[i] <- pixels
            handles.[i] <- ticket
            ticket
    let dispatch (word: int64) =
        let op = word >>> 48
        let payload = word &&& 0xFFFFFFFFFFFFL
        let key = payload >>> 16
        let arg = int (payload &&& 65535L)
        if op = 1L && key >= 1L && key <= 3L && arg <= Checkbox.full then create (int key) arg
        elif (op = 2L || op = 3L) && key <> 0L then
            let mutable i = 0
            while i < handles.Length && handles.[i] <> key do i <- i + 1
            if i = handles.Length then -1L
            elif op = 2L && arg < drawings.[i].Length then int64 drawings.[i].[arg]
            elif op = 3L && arg = 0 then
                drawings.[i] <- empty
                handles.[i] <- 0L
                1L
            else -1L
        elif op = 4L && payload >= 1L && payload <= 3L then int64 (Checkbox.side (int payload))
        elif op = 5L then Widget.transition payload
        elif op = 6L && payload = 0L then collect () // return measured live bytes
        else -1L
    publish slot dispatch
    collect ()
