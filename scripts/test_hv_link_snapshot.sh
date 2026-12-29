#!/usr/bin/env bash
# Run the VM link's production copySnapshot over host byte storage.
set -eu
cd "$(dirname "$0")/.."
testfile=$(mktemp --suffix=.fsx)
trap 'rm -f "$testfile"' EXIT
{
printf '#load "%s/services/virtualization/hv_link_abi.fs"\n' "$PWD"
cat <<'FS'
open System
[<Measure>] type bytes
type KPtr = int
type Link = { Host: bool; Frames: KPtr[]; Bulk: KPtr[] }
type Lane = { OwnPage: int; PeerPage: int }
let check condition msg = if not condition then failwith msg

// One arena: a null page, two lanes, the bulk aperture, then local memory. The
// aperture pages are permuted, so no two logical neighbors are adjacent.
let page = 4096
let chunk = 2 * 1024 * 1024
let frames = Array.init 64 (fun i -> (1 + (i * 37 + 11) % 64) * page)
let bulk = Array.init 4096 (fun i -> (65 + (i * 1237 + 5) % 4096) * page)
let localBase = (65 + 4096) * page
let pristine = Array.zeroCreate<byte> (localBase + page + 5 * (chunk + page))
Random(1).NextBytes pristine
let memory = Array.copy pristine

// The local buffer: extents of (offset, length, address). Pointers to bytes at
// or beyond denied are refused, although bufSpan still reports them.
let handle = 7
let mutable extents : struct (int * int * KPtr)[] = [||]
let mutable denied = Int32.MaxValue
let mutable lookups = 0
let grants = ResizeArray<struct (KPtr * int)>()
let extentAt offset = extents |> Array.tryFind (fun (struct (start, length, _)) -> offset >= start && offset < start + length)

let kptrNull = 0
let kIsNull (p: KPtr) = p = 0
let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int off
let bufSpan (buffer: int) (offset: int) : int =
    check (buffer = handle) "wrong buffer"
    lookups <- lookups + 1
    match extentAt offset with
    | Some (struct (start, length, _)) -> start + length - offset
    | None -> 0
let bufAtPtr (buffer: int) (offset: int) (count: int) : KPtr =
    check (buffer = handle) "wrong buffer"
    lookups <- lookups + 1
    match extentAt offset with
    | Some (struct (start, length, address)) when count > 0 && offset + count <= min denied (start + length) ->
        let p = address + offset - start
        grants.Add(struct (p, count))
        p
    | _ -> kptrNull
// Local bytes need a granted pointer; an aperture page maps only itself.
let kCopy (dst: KPtr) (src: KPtr) (size: int<bytes>) =
    let n = int size
    let mapped p =
        if p >= localBase then grants.Exists(fun (struct (start, length)) -> p >= start && p + n <= start + length)
        else p >= page && p / page = (p + n - 1) / page
    check (n > 0 && mapped dst && mapped src) (sprintf "copy of %d bytes touched unavailable memory" n)
    Array.Copy(memory, src, memory, dst, n)
FS
sed -n '/^let private copySnapshot /,/^let private publish /{ /^let private publish /!p; }' services/virtualization/hv_link_guest.fs
cat <<'FS'
let contiguous capacity = [| struct (0, capacity, localBase + page) |]
// 2 MiB extents, out of order and with a guard page around each.
let split capacity =
    [| for i in 0 .. (capacity - 1) / chunk ->
        struct (i * chunk, min chunk (capacity - i * chunk), localBase + page + [| 3; 0; 4; 1 |].[i] * (chunk + page)) |]

let run succeeds name layout limit size =
    for host in [ true; false ] do
        for toWindow in [ true; false ] do
            let at msg = sprintf "%s, %d bytes, host %b, toWindow %b: %s" name size host toWindow msg
            extents <- layout
            denied <- limit
            lookups <- 0
            grants.Clear()
            Array.blit pristine 0 memory 0 memory.Length
            // Lane 1: guest half at page 32, host half at page 48.
            let link = { Host = host; Frames = frames; Bulk = bulk }
            let lane = if host then { OwnPage = 48; PeerPage = 32 } else { OwnPage = 32; PeerPage = 48 }
            let result =
                try copySnapshot link lane handle size toWindow
                with e -> failwith (at e.Message)
            check (result = succeeds) (at (sprintf "returned %b" result))
            // Where each available byte belongs. The host writes the host half.
            let hostHalf = (host = toWindow)
            let pieces =
                [| for offset in 0 .. page .. size - 1 do
                    match extentAt offset with
                    | Some (struct (start, length, address)) ->
                        let count = min (min page (size - offset)) (min limit (start + length) - offset)
                        let i = offset / page
                        let window =
                            if size > 61440 then bulk.[(if hostHalf then 2048 else 0) + i]
                            else frames.[(if hostHalf then 49 else 33) + i]
                        let local = address + offset - start
                        if count > 0 then
                            if toWindow then struct (window, local, count) else struct (local, window, count)
                    | None -> () |]
            // The whole arena is compared, so every other byte is a guard. After a
            // failure, a prefix of the available bytes may have been copied.
            let expected = Array.copy pristine
            for struct (dst, src, count) in pieces do
                if succeeds then Array.blit pristine src expected dst count
                else Array.blit pristine dst memory dst count
            check (MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(memory), ReadOnlySpan<byte>(expected)))
                (at "wrong bytes or a guard was overwritten")
            // Lookups follow the extents, not the pages. A loose bound on purpose.
            let pages = (size + page - 1) / page
            if succeeds && pages >= 256 then
                check (lookups * 16 <= pages) (at (sprintf "%d buffer lookups for %d pages" lookups pages))

let unlimited = Int32.MaxValue
let roundUp size = (size + page - 1) / page * page
// Capacity beyond the snapshot must not be copied.
for size in [ 1; page; 5 * page + 123; 61440; 61441; 8 * 1024 * 1024 ] do
    run true "contiguous" (contiguous (roundUp size + page)) unlimited size
for size in [ chunk + page + 7; 1222 * 880 * 4 ] do
    run true "split" (split (roundUp size)) unlimited size

for size in [ 5000; 3 * 1024 * 1024 ] do
    run false "inaccessible" [||] unlimited size
    run false "first pointer denied" (contiguous (roundUp size)) 0 size
run false "truncated" (contiguous (2 * page)) unlimited 20000
run false "truncated" (split (chunk + 2 * page)) unlimited (2 * chunk)
run false "pointer denied within the span" (contiguous (5 * page)) (2 * page) 20000
run false "second extent denied" (split (2 * chunk)) chunk (2 * chunk)
printfn "PASS: snapshot copies both ways on both sides, splits, partial pages, guards, refusals and lookup count"
FS
} > "$testfile"
dotnet fsi --exec "$testfile"
