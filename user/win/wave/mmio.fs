/// RIFF chunk walking for the read-only mmio functions. Offsets and limits are absolute file
/// positions, and limits are exclusive. The caller does all file access. Nothing here allocates.
module Mmio

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read32")>]
let private ptrRead32 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write32")>]
let private ptrWrite32 (address: int64) (value: int) : unit = failwith "intrinsic"

// --- MMCKINFO ---------------------------------------------------------------

let [<Literal>] Id = 0L
let [<Literal>] Size = 4L
let [<Literal>] Type = 8L
let [<Literal>] DataOffset = 12L // First payload byte; a container's payload begins with its type.
let [<Literal>] Flags = 16L

let [<Literal>] Riff = 0x46464952L
let [<Literal>] List = 0x5453494CL

let private read (address: int64) : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL

let private isContainer (id: int64) : bool = id = Riff || id = List

/// End of a chunk including its pad byte, or -1 if the chunk is malformed or passes `limit`.
let private paddedEnd (id: int64) (size: int64) (data: int64) (limit: int64) : int64 =
    let next = data + size + (size &&& 1L)
    if next > limit || (isContainer id && (size < 4L || (size &&& 1L) <> 0L)) then -1L
    else next

// --- entries ----------------------------------------------------------------

/// Padded end of the chunk described by the MMCKINFO at `ck`, or -1.
[<UnmanagedCallersOnly(EntryPoint = "MmioChunkEnd")>]
let chunkEnd (ck: int64) (limit: int64) : int64 =
    let data = read (ck + DataOffset)
    if data < 8L then -1L
    else paddedEnd (read (ck + Id)) (read (ck + Size)) data limit

/// Search sibling chunks from `start`, given `count` file bytes at `window`. `wanted` holds the
/// id in its low half and the container type in its high half; zero matches anything.
/// Returns 0 with `result` filled; `limit` if at least one sibling was skipped and they end exactly
/// there without a match; a header offset between `start` and `limit` to refill from; or -1 if a
/// chunk is malformed, a fragment too short for a header remains, or `window` lacks the first header.
/// An empty range (`start` = `limit`) is also -1.
[<UnmanagedCallersOnly(EntryPoint = "MmioFind")>]
let find (window: int64) (count: int64) (start: int64) (limit: int64) (wanted: int64) (result: int64) : int64 =
    let wantedId = wanted &&& 0xFFFFFFFFL
    let wantedType = (wanted >>> 32) &&& 0xFFFFFFFFL
    let mutable at = start
    let mutable outcome = -1L
    let mutable searching = true
    while searching do
        let header = window + (at - start)
        let available = start + count - at
        let id = if available >= 8L then read header else 0L
        let need = if isContainer id then 12L else 8L
        if limit - at < need then
            if at = limit && at > start then outcome <- limit
            searching <- false
        elif available < need then
            // No progress is possible if even the first header is missing.
            if at > start then outcome <- at
            searching <- false
        else
            let size = read (header + 4L)
            let kind = if isContainer id then read (header + 8L) else 0L
            let next = paddedEnd id size (at + 8L) limit
            if next < 0L then searching <- false
            elif (wantedId = 0L || wantedId = id) && (wantedType = 0L || wantedType = kind) then
                ptrWrite32 (result + Id) (int id)
                ptrWrite32 (result + Size) (int size)
                ptrWrite32 (result + Type) (int kind)
                ptrWrite32 (result + DataOffset) (int (at + 8L))
                ptrWrite32 (result + Flags) 0
                outcome <- 0L
                searching <- false
            else at <- next
    outcome
