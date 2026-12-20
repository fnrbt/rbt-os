module Rbo

// Shared RBTAOTM1 reader. The provider must trust the compiler and the
// source of these bytes: neither linker is an x64 sandbox.
type Reader = { Input: byte[]; mutable Pos: int; Limit: int }

// Negative Pos is sticky. Check lengths by subtraction before advancing,
// including for skipped records (the GC table is opaque to a scalar caller).
let take r n =
    let p = r.Pos
    if p < 0 || n < 0 || n > r.Limit - p then
        r.Pos <- -1
        -1
    else
        r.Pos <- p + n
        p

let octet r =
    let p = take r 1
    if p < 0 then 0 else int r.Input.[p]

let wordAt (b: byte[]) p =
    int b.[p] ||| (int b.[p+1] <<< 8) ||| (int b.[p+2] <<< 16) ||| (int b.[p+3] <<< 24)

let word r =
    let p = take r 4
    if p < 0 then 0 else wordAt r.Input p

let addend r =
    let low = word r
    let high = word r
    (int64 high <<< 32) ||| (int64 low &&& 0xFFFFFFFFL)

// Keep length-prefixed UTF-8 names in the input. Only reserved names are
// compared with ASCII literals; user symbols match byte for byte.
let name r =
    let p = r.Pos
    let n = word r
    if n <= 0 || take r n < 0 then
        r.Pos <- -1
        -1
    else p

let named b p (s: string) =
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
let align n a = if a < 2 then n else (n + a - 1) &&& -a
let private limit = 2097152

type Section = { Start: int; Length: int; Align: int }

let private sections r maxSection maxData =
    let parts = Array.zeroCreate<Section> 3
    let mutable seen = 0
    for i = 0 to 2 do
        let k = section r.Input (name r)
        let a = word r
        let n = word r
        let p = take r n
        if k < 0 || seen &&& (1 <<< k) <> 0 || not (alignment a) || p < 0 || n > maxSection ||
           (k = 2 && n > maxData) then r.Pos <- -1
        else
            seen <- seen ||| (1 <<< k)
            parts.[k] <- { Start = p; Length = n; Align = max 1 a }
            // Neither loader admits initialized statics.
            if k = 2 then
                for j = p to p + n - 1 do
                    if r.Input.[j] <> 0uy then r.Pos <- -1
    parts

// Open addressing with at least half the slots empty. A slot holds the
// input offset of the symbol record, never a pointer into the process heap.
let private slot (b: byte[]) (names: byte[]) (table: int[]) p =
    let n = wordAt b p
    let mutable hash = 0
    for i = p + 4 to p + 3 + n do hash <- hash * 31 + int b.[i]
    let mutable k = (hash &&& 0x7FFFFFFF) % table.Length
    let mutable found = false
    while table.[k] <> 0 && not found do
        let q = table.[k]
        if wordAt names q = n then
            let mutable i = 0
            while i < n && b.[p+4+i] = names.[q+4+i] do i <- i + 1
            found <- i = n
        if not found then k <- (k + 1) % table.Length
    k

let private symbols r version (parts: Section[]) (table: int[]) managed =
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
           (not managed && size > 0 && named r.Input p "__rbt_heap_literals") then r.Pos <- -1
        else
            let index = slot r.Input r.Input table p
            if table.[index] <> 0 then r.Pos <- -1
            else table.[index] <- p
            if export = 1 && named r.Input p "<main>" then
                if k <> 0 || size = 0 then r.Pos <- -1 else entry <- off
        i <- i + 1
    entry

type Object =
    { Bytes: byte[]; Parts: Section[]; Symbols: int[]; Entry: int; Relocs: int; Limit: int }

// A bundle's objects share the input array. Keep all offsets absolute but
// constrain every read (including a malformed tail) to this object's slice.
let parseRange (input: byte[]) start length managed maxData =
    let valid = start >= 0 && length >= 0 && start <= input.Length - length
    let r = { Input = input; Pos = (if valid then start else -1); Limit = start + length }
    let magic = word r
    let magic2 = word r
    let version = word r
    if magic <> 0x41544252 || magic2 <> 0x314D544F || (version <> 1 && version <> 2) ||
       word r <> 0 || word r <> 3 then None
    else
        let parts = sections r (if managed then length else limit) maxData
        let count = word r
        // Even a v1 symbol with a one-byte name takes at least 23 bytes.
        if r.Pos < 0 || count <= 0 || count > (r.Limit - r.Pos) / 23 then None
        else
            let table = Array.zeroCreate<int> (2 * count)
            let entry = symbols r version parts table managed
            if r.Pos < 0 then None
            else Some { Bytes = input; Parts = parts; Symbols = table; Entry = entry; Relocs = r.Pos; Limit = r.Limit }

let parse (input: byte[]) managed maxData = parseRange input 0 input.Length managed maxData

let relocations m = { Input = m.Bytes; Pos = m.Relocs; Limit = m.Limit }

// Return the validated symbol record offset, or zero for an unresolved name.
let lookup m source p = m.Symbols.[slot source m.Bytes m.Symbols p]

let find m key =
    let mutable i = 0
    let mutable symbol = 0
    while i < m.Symbols.Length && symbol = 0 do
        let p = m.Symbols.[i]
        if p <> 0 && named m.Bytes p key then symbol <- p
        i <- i + 1
    symbol

let symbol m p =
    let b = m.Bytes
    let sec = p + 4 + wordAt b p
    let off = sec + 4 + wordAt b sec
    struct (section b sec, wordAt b off, wordAt b (off + 4), b.[off+8] = 1uy)

// The managed linker patches the final address directly, or a distinct ELF
// staging address. In both cases only the caller can publish the result.
#if RBO_HOST
open System.Runtime.InteropServices
let copyTo (b: byte[]) offset n (dst: int64) = Marshal.Copy(b, offset, nativeint dst, n)
let rd32 (p: int64) = Marshal.ReadInt32(nativeint p)
let wr8 (p: int64) v = Marshal.WriteByte(nativeint p, byte v)
let wr32 (p: int64) v = Marshal.WriteInt32(nativeint p, v)
let wr64 (p: int64) v = Marshal.WriteInt64(nativeint p, v)

// Compare against the offline packer without an IPC runtime.
let private put8 (image: byte[]) i v = image.[i] <- byte v
let private put32 image i v =
    for j = 0 to 3 do put8 image (i + j) (v >>> (8 * j))
let private build size write =
    let image = Array.zeroCreate<byte> size
    if write image then Some image else None
#else
let copyTo (b: byte[]) offset n dst =
    let ptr = kptrOf dst
    for i = 0 to n - 1 do kWr8 ptr (i * 1<bytes>) (int b.[offset+i])
let rd32 p = kRd32 (kptrOf p) 0<bytes>
let wr8 p v = kWr8 (kptrOf p) 0<bytes> v
let wr32 p v = kWr32 (kptrOf p) 0<bytes> v
let wr64 p v = kWr64 (kptrOf p) 0<bytes> v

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

// Scalar boxes admit no imports, absolute addresses or data relocations.
let private relocate m text ro image =
    let r = relocations m
    let parts = m.Parts
    let count = word r
    let mutable i = 0
    if count < 0 || count > parts.[0].Length then r.Pos <- -1
    while i < count && r.Pos >= 0 do
        let instruction = word r
        let form = octet r
        let site = word r
        let kind = octet r
        let p = name r
        let addend = addend r
        let width = if form = 0 then 1 else 4
        if r.Pos < 0 || instruction < 0 || instruction > site || site > parts.[0].Length - width ||
           form > 2 || kind > 1 || (form = 0 && kind <> 0) then r.Pos <- -1
        else
            let sym = lookup m r.Input p
            if sym = 0 then r.Pos <- -1
            else
                let struct (k, off, _, _) = symbol m sym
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
    take r gcSize >= 0 && r.Pos = r.Limit

let load (input: byte[]) =
    match parse input false 8 with
    | Some m when m.Entry >= 0 ->
        let code = m.Parts.[0]
        let data = m.Parts.[1]
        let text = align 16 code.Align
        let textEnd = text + code.Length
        let ro = align textEnd data.Align
        let size = ro + data.Length
        if size > limit then None
        else
            build size (fun image ->
                put32 image 0 0x31584252
                put32 image 4 size
                put32 image 8 (text + m.Entry)
                put32 image 12 textEnd
                for j = 0 to code.Length - 1 do put8 image (text + j) (int input.[code.Start + j])
                for j = 0 to data.Length - 1 do put8 image (ro + j) (int input.[data.Start + j])
                relocate m text ro image)
    | _ -> None
