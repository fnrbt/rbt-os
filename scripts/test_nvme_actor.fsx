#load "../lib/protocols/NvmeWire.fs"
#load "../drivers/storage/NvmeActor.fs"

open NvmeWire

let expect label expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" label expected actual

let session () =
    let run = Actor.create ()
    fun op payload ->
        let reply = run (message op payload)
        expect "operation" op (operation reply)
        body reply

let call = session ()
let cap = (1L <<< 37) ||| 15L
let id = identify 0 3 -1 3
let format = formats 0x25 22
let entry = descriptor 22 (12 <<< 16)
expect "identify before CAP" 0L (call controller id)
for invalid in [15L; 1L <<< 37; cap ||| (1L <<< 48); cap ||| (9L <<< 32); cap ||| (1L <<< 52)] do
    expect "unsupported CAP" 0L (call capabilities invalid)
    expect "failed CAP cannot identify" 0L (call controller id)
let largest = call capabilities (cap ||| 65535L ||| (8L <<< 32) ||| (255L <<< 24))
expect "pool depth, last safe stride, largest timeout" (64, 1024, 127500000) (depthOf largest, strideOf largest, timeoutOf largest)
let ordinary = call capabilities cap
expect "small queue, zero TO" (16, 4, 500000) (depthOf ordinary, strideOf ordinary, timeoutOf ordinary)
expect "format before identify" 0L (call selectFormat format)
let limits = call controller id
expect "MDTS, unsigned NN, VWC" (32768, 64, 1) (bytesOf limits, scanOf limits, cacheOf limits)
expect "geometry before selection" 0L (call geometry entry)
expect "FLBAS extension" 22L (call selectFormat format)
expect "another controller cannot consume selection" 0L (session () geometry entry)
let plan = call geometry entry
expect "4 KiB namespace bounded by MDTS" (4096, 8) (sizeOf plan, countOf plan)
expect "consume only once" 0L (call geometry entry)
expect "FLBAS above NLBAF" 0L (call selectFormat (formats 0x25 20))
expect "NLBAF above table" 0L (call selectFormat (formats 0 64))
expect "reserved request bits" 0L (call selectFormat 65536L)
expect "old FLBAS ignores high bits" 6L (call selectFormat (formats 0x65 15))
expect "different descriptor" 0L (call geometry entry)
expect "failed commit consumed selection" 0L (call geometry (descriptor 6 (9 <<< 16)))
for bad in [8 <<< 16; 13 <<< 16; (9 <<< 16) ||| 8; -1] do
    expect "select first slot" 1L (call selectFormat 0L)
    expect "unsupported or metadata LBAF" 0L (call geometry (descriptor 1 bad))
for mdts in [0; 5; 255] do
    let unlimited = call controller (identify 0 mdts 4 2)
    expect "saturate before shift" (131072, 4, 0) (bytesOf unlimited, scanOf unlimited, cacheOf unlimited)
    expect "last slot" 64L (call selectFormat (formats 0x6f 63))
    expect "512-byte block limit" 256 (countOf (call geometry (descriptor 64 (9 <<< 16))))
expect "reselect" 22L (call selectFormat format)
expect "changed MPSMIN" 0L (call controller (identify 1 3 1 0))
expect "no stale descriptor" 0L (call geometry entry)
expect "no stale limits" 0L (call selectFormat format)
expect "unknown operation" 0L (call 99 0L)
printfn "NVMe actor checks passed"
