// ELF64 subset emitted by EngineImage. Sparse BSS reserves VM address space,
// not RAM: a writable page is instantiated on its first access in each world.
module EngineElf

open Rbt.Stdlib

let headerSize = 65536
let stackTop = 0x803FF00000L
let stackBase = stackTop - 8388608L

type Load = { Start: int64; Finish: int64; Offset: int; Size: int; Flags: int }
type Image = { Entry: int64; Loads: Load[] }

let private allowed start finish =
    (start >= 0x8000000000L && finish <= stackBase) ||
    (start >= 0x400000000000L && finish <= 0x800000000000L)

let parse (header: byte[]) length =
    let word i = BitConverter.ToInt32(header, i)
    let wide i = BitConverter.ToInt64(header, i)
    if header.Length < 64 || length < headerSize || length % 4096 <> 0 ||
       word 0 <> 0x464C457F || word 4 &&& 0xFFFFFF <> 0x10102 ||
       word 16 <> 0x3E0002 || word 20 <> 1 || wide 32 <> 64L || word 52 <> 0x380040 then None
    else
        let entry = wide 24
        let count = word 56 &&& 65535
        if count = 0 || count > (min header.Length headerSize - 64) / 56 then None
        else
            let mutable previous = 0L
            let mutable valid = true
            let mutable executable = false
            let loads = Array.init count (fun i ->
                let p = 64 + i * 56
                let flags = word (p+4)
                let offset = wide (p+8)
                let start = wide (p+16)
                let size = wide (p+32)
                let memory = wide (p+40)
                let finish = start + memory
                valid <- valid && word p = 1 && (flags = 4 || flags = 5 || flags = 6) &&
                         offset >= int64 headerSize && offset <= int64 length && offset % 4096L = 0L &&
                         size >= 0L && size <= int64 length - offset && size <= memory &&
                         start >= previous && start % 4096L = 0L && finish > start && finish % 4096L = 0L &&
                         allowed start finish && wide (p+48) = 4096L
                if flags = 5 && entry >= start && entry - start < size then executable <- true
                previous <- finish
                { Start = start; Finish = finish; Offset = int offset; Size = int size; Flags = flags })
            if valid && executable then Some { Entry = entry; Loads = loads } else None

let find image address =
    let mutable lo = 0
    let mutable hi = image.Loads.Length
    while lo < hi do
        let mid = lo + (hi - lo) / 2
        if image.Loads.[mid].Finish <= address then lo <- mid + 1 else hi <- mid
    if lo < image.Loads.Length && image.Loads.[lo].Start <= address then lo else -1
