module Rbo

// The scalar subset of RBTAOTM1 (tools/osimg/box.fsx). The provider must
// trust the compiler and the source of these bytes: linking is not an x64
// sandbox. No external symbols, mutable storage, or absolute addresses.
type private Reader = { Input: byte[]; mutable Pos: int }

// Negative Pos is sticky. Check lengths by subtraction before advancing,
// including for skipped records (the GC table is opaque to a scalar caller).
let private take r n =
    let p = r.Pos
    if p < 0 || n < 0 || n > r.Input.Length - p then
        r.Pos <- -1
        -1
    else
        r.Pos <- p + n
        p

let private octet r =
    let p = take r 1
    if p < 0 then 0 else int r.Input.[p]

let private wordAt (b: byte[]) p =
    int b.[p] ||| (int b.[p+1] <<< 8) ||| (int b.[p+2] <<< 16) ||| (int b.[p+3] <<< 24)

let private word r =
    let p = take r 4
    if p < 0 then 0 else wordAt r.Input p

// Keep length-prefixed UTF-8 names in the input. Only reserved names are
// compared with ASCII literals; user symbols match byte for byte.
let private name r =
    let p = r.Pos
    let n = word r
    if n <= 0 || take r n < 0 then
        r.Pos <- -1
        -1
    else p

let private named b p (s: string) =
    let mutable i = 0
    if p >= 0 && wordAt b p = s.Length then
        while i < s.Length && int b.[p+4+i] = int s.[i] do i <- i + 1
    i = s.Length

let private section b p =
    if named b p ".text" then 0
    elif named b p ".rodata" then 1
    elif named b p ".data" then 2
    else -1

let private alignment a = a >= 0 && a <= 4096 && a &&& (a - 1) = 0
let private align n a = if a < 2 then n else (n + a - 1) &&& -a
let private limit = 2097152

type private Section = { Start: int; Length: int; Align: int }

let private sections r =
    let parts = Array.zeroCreate<Section> 3
    let mutable seen = 0
    for i = 0 to 2 do
        let k = section r.Input (name r)
        let a = word r
        let n = word r
        let p = take r n
        if k < 0 || seen &&& (1 <<< k) <> 0 || not (alignment a) || p < 0 || n > limit ||
           (k = 2 && n > 8) then r.Pos <- -1
        else
            seen <- seen ||| (1 <<< k)
            parts.[k] <- { Start = p; Length = n; Align = max 1 a }
            // rbtc emits one empty statics slot even for scalar code.
            if k = 2 then
                for j = p to p + n - 1 do
                    if r.Input.[j] <> 0uy then r.Pos <- -1
    parts

// Open addressing with at least half the slots empty. A slot holds the
// input offset of the symbol record, never a pointer into the process heap.
let private slot (b: byte[]) (table: int[]) p =
    let n = wordAt b p
    let mutable hash = 0
    for i = p + 4 to p + 3 + n do hash <- hash * 31 + int b.[i]
    let mutable k = (hash &&& 0x7FFFFFFF) % table.Length
    let mutable found = false
    while table.[k] <> 0 && not found do
        let q = table.[k]
        if wordAt b q = n then
            let mutable i = 0
            while i < n && b.[p+4+i] = b.[q+4+i] do i <- i + 1
            found <- i = n
        if not found then k <- (k + 1) % table.Length
    k

let private symbols r version (parts: Section[]) (table: int[]) =
    let mutable entry = -1
    let mutable i = 0
    while i < table.Length / 2 && r.Pos >= 0 do
        let p = name r
        let k = section r.Input (name r)
        let off = word r
        let size = word r
        let export = octet r
        let a = if version = 2 then word r else 0
        if r.Pos < 0 || k < 0 || off < 0 || size < 0 || off > parts.[k].Length - size ||
           export > 1 || not (alignment a) || a > parts.[k].Align || align off a <> off ||
           (size > 0 && named r.Input p "__rbt_heap_literals") then r.Pos <- -1
        else
            let index = slot r.Input table p
            if table.[index] <> 0 then r.Pos <- -1
            else table.[index] <- p
            if export = 1 && named r.Input p "<main>" then
                if k <> 0 || size = 0 then r.Pos <- -1 else entry <- off
        i <- i + 1
    entry

#if RBO_HOST
// Compare against the offline packer without an IPC runtime.
let private put8 (image: byte[]) i v = image.[i] <- byte v
let private put32 image i v =
    for j = 0 to 3 do put8 image (i + j) (v >>> (8 * j))
let private build size write =
    let image = Array.zeroCreate<byte> size
    if write image then Some image else None
#else
// Build directly in zeroed private pages. Only boxSeal may publish them;
// every failure, including a late invalid relocation, returns the builder.
let private put8 p i v = kWr8 p (i * 1<bytes>) v
let private put32 p i v = kWr32 p (i * 1<bytes>) v
let private build size write : BoxImage option =
    let h = bufAllocPrivate (size * 1<bytes>)
    if h = 0 then None
    else
        let result = if write (bufAtPtr h 0 size) then boxSeal h else None
        match result with None -> bufRelease h | Some _ -> ()
        result
#endif

let private relocate r (table: int[]) (parts: Section[]) text ro image =
    let count = word r
    let mutable i = 0
    if count < 0 || count > parts.[0].Length then r.Pos <- -1
    while i < count && r.Pos >= 0 do
        let instruction = word r
        let form = octet r
        let site = word r
        let kind = octet r
        let p = name r
        let low = word r
        let high = word r
        let addend = (int64 high <<< 32) ||| (int64 low &&& 0xFFFFFFFFL)
        let width = if form = 0 then 1 else 4
        if r.Pos < 0 || instruction < 0 || instruction > site || site > parts.[0].Length - width ||
           form > 2 || kind > 1 || (form = 0 && kind <> 0) then r.Pos <- -1
        else
            let sym = table.[slot r.Input table p]
            if sym = 0 then r.Pos <- -1
            else
                // Both strings and the offset were checked in the symbol pass.
                let sec = sym + 4 + wordAt r.Input sym
                let k = section r.Input sec
                let off = wordAt r.Input (sec + 4 + wordAt r.Input sec)
                if (k <> 0 && not (k = 1 && kind = 1)) ||
                   addend < -(int64 off) || addend >= int64 (parts.[k].Length - off) then r.Pos <- -1
                else
                    let target = (if k = 0 then text else ro) + off + int addend
                    let delta = target - (text + site + width)
                    if width = 4 then put32 image (text + site) delta
                    elif delta >= -128 && delta <= 127 then put8 image (text + site) (delta &&& 255)
                    else r.Pos <- -1
        i <- i + 1
    // No data relocations. The GC blob must consume the entire remainder.
    if word r <> 0 then r.Pos <- -1
    let gcSize = word r
    take r gcSize >= 0 && r.Pos = r.Input.Length

let load (input: byte[]) =
    let r = { Input = input; Pos = 0 }
    let magic = word r
    let magic2 = word r
    let version = word r
    if magic <> 0x41544252 || magic2 <> 0x314D544F || (version <> 1 && version <> 2) ||
       word r <> 0 || word r <> 3 then None
    else
        let parts = sections r
        let count = word r
        // Even a v1 symbol with a one-byte name takes at least 23 bytes.
        if r.Pos < 0 || count <= 0 || count > (input.Length - r.Pos) / 23 then None
        else
            let code = parts.[0]
            let data = parts.[1]
            let text = align 16 code.Align
            let textEnd = text + code.Length
            let ro = align textEnd data.Align
            let size = ro + data.Length
            if size > limit then None
            else
                let table = Array.zeroCreate<int> (2 * count)
                let entry = symbols r version parts table
                if r.Pos < 0 || entry < 0 then None
                else
                    build size (fun image ->
                        put32 image 0 0x31584252
                        put32 image 4 size
                        put32 image 8 (text + entry)
                        put32 image 12 textEnd
                        for j = 0 to code.Length - 1 do put8 image (text + j) (int input.[code.Start + j])
                        for j = 0 to data.Length - 1 do put8 image (ro + j) (int input.[data.Start + j])
                        relocate r table parts text ro image)
