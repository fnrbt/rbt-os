// Checked subset of the freestanding decoder ELF and the RBM1 wire format.
// Shared by the ring-3 host and the native loader/response tests.
module MediaProtocol

open Rbt.Stdlib

let magic = 0x314D4252
let image = 1
let openStream = 2
let next = 3
let seek = 4
let outputBytes = 67108864
let inputLimit = 268435456
let decoderLimit = 33554432
let headerBytes = 64 + 3 * 56
let mapping = 0x8020000000L
let output = mapping + 4096L
let input = output + int64 outputBytes
let stackTop = 0x803FF00000L
let stackBase = stackTop - 8388608L

type Segment = { Start: int64; Finish: int64; Offset: int; Size: int; Flags: int }
type Layout = { Entry: int64; Loads: Segment[] }

// The link script emits exactly RX, R, RW. Only file-backed text may be
// entered. Validate by subtraction before rounding up a partial last page.
let parse (header: byte[]) length =
    let word i = BitConverter.ToInt32(header, i)
    let wide i = BitConverter.ToInt64(header, i)
    if header.Length < headerBytes || length < headerBytes || length > decoderLimit ||
       word 0 <> 0x464C457F || word 4 &&& 0xFFFFFF <> 0x10102 ||
       word 16 <> 0x3E0002 || word 20 <> 1 || wide 32 <> 64L ||
       word 52 <> 0x380040 || word 56 &&& 65535 <> 3 then None
    else
        let entry = wide 24
        let mutable previous = 0x8000000000L
        let mutable valid = true
        let loads = Array.init 3 (fun i ->
            let p = 64 + i * 56
            let flags = word (p+4)
            let offset = wide (p+8)
            let start = wide (p+16)
            let size = wide (p+32)
            let memory = wide (p+40)
            valid <- valid && word p = 1 && flags = (if i = 0 then 5 elif i = 1 then 4 else 6) &&
                     offset >= 0L && offset <= int64 length && offset % 4096L = 0L &&
                     size >= 0L && size <= int64 length - offset && size <= memory &&
                     start >= previous && start % 4096L = 0L && start < mapping &&
                     memory > 0L && memory <= mapping - start && wide (p+48) = 4096L &&
                     (i <> 0 || (entry >= start && entry - start < size))
            if valid then previous <- (start + memory + 4095L) &&& -4096L
            { Start = start; Finish = previous; Offset = int offset; Size = int size; Flags = flags })
        if valid then Some { Entry = entry; Loads = loads } else None

let find layout address =
    let mutable i = 0
    while i < layout.Loads.Length && address >= layout.Loads.[i].Finish do i <- i + 1
    if i < layout.Loads.Length && address >= layout.Loads.[i].Start then i else -1

// Never derive a copy range from dimensions until it has been checked
// against the byte count and the actual output aperture.
let validFrame tracks status length width height samples =
    length > 0 && length <= outputBytes && length % 4 = 0 &&
    (if status = 1 then
         tracks &&& 1 <> 0 && width > 0 && height > 0 && samples = 0 &&
         int64 width * int64 height = int64 (length / 4)
     elif status = 2 then tracks &&& 2 <> 0 && samples = length / 4
     else false)
