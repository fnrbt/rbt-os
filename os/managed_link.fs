module ManagedLink

open Rbo

// Trusted RBTAOTM1 objects only. Closure indices and permanent references are
// immediates, not relocations. The provider ABI assigns a range per guest at
// compile time; an entry alias identifies the range even after a file rename.
let functions = 32
// A separately tagged, single-guest image has no neighbours to collide
// with. Its function table starts at index zero and is sized from the RBO.
let singleFunctions = 4096
let singleBytes = 8 * 1024 * 1024
let literalBytes = 4096
let stdlibRoot = 5
// Publication slots are compiled into the initializer. A library that
// publishes directly into slot 1 cannot satisfy the separate export ABI.
let identity id =
    if id = 1 then "__managed_v1_1_root_" + string stdlibRoot
    else "__managed_v1_" + string id
let files () = [| "App.rbo"; "Stdlib.rbo"; "First.rbo"; "Second.rbo"; "Stubs.rbo"; "Runtime.rbo" |]

// Offsets from the same refcounted base. The runtime follows linked bitmap
// frames (not a global PC registry). Keep the static return-PC maps scoped to
// this image too: check the collector edges before publishing code, and drop
// both code and metadata when the last executing heap releases its grant.
type Range = { Text: int; Length: int; Rodata: int; Map: int }
type Layout =
    { Ranges: Range[]; Table: int; Literals: int; LiteralSize: int; Size: int; Entry: int; Initializers: int[] }
type Plan = { Objects: Rbo.Object[]; Maps: int[]; Layout: Layout }

// Parse RBTGCTB1 once, including the bounds of the indirect slices. Offsets
// in this format are relative to the beginning of the whole object's text.
let private gcStart m required =
    let r = relocations m
    let skipRecords header limit =
        let count = word r
        if count < 0 || count > limit then r.Pos <- -1
        let mutable i = 0
        while i < count && r.Pos >= 0 do
            if header = 4 then name r |> ignore
            take r header |> ignore
            name r |> ignore
            take r 8 |> ignore
            i <- i + 1
    skipRecords 10 m.Parts.[0].Length
    skipRecords 4 (m.Parts.[2].Length / 8)
    let size = word r
    let start = r.Pos
    if start < 0 || size <> m.Limit - start then -1
    elif size = 0 && not required then start
    elif size < 28 || word r <> 0x47544252 || word r <> 0x31425443 || word r <> 1 then -1
    else
        let funcs = word r
        let points = word r
        let bitmaps = word r
        let names = word r
        if funcs < 0 || (required && funcs = 0) || points < 0 || bitmaps < 0 || names < 0 ||
           28L + 28L * (int64 funcs + int64 points) + 8L * int64 bitmaps + int64 names <> int64 size then -1
        else
            let mutable endCode = 0
            let mutable next = 0
            for i = 0 to funcs - 1 do
                let pc = word r
                let n = word r
                let frame = word r
                let first = word r
                let count = word r
                let key = word r
                let length = word r
                if pc < endCode || n <= 0 || pc > m.Parts.[0].Length - n || frame < 0 || first <> next ||
                   count < 0 || first > points - count || key < 0 || length <= 0 || key > names - length then r.Pos <- -1
                endCode <- pc + n
                next <- first + count
                let mutable previous = pc - 1
                let mutable j = 0
                while j < count && r.Pos >= 0 do
                    let p = start + 28 + (funcs + first + j) * 28
                    let at offset = wordAt m.Bytes (p + offset)
                    let ret = at 0
                    let slots = at 12
                    let bitmap = at 20
                    let words = at 24
                    if ret <= previous || ret >= endCode || at 4 <> frame || slots < 0 || at 16 < 0 || at 16 > 1 ||
                       bitmap < 0 || words < 0 || bitmap > bitmaps - words || int64 words <> (int64 slots + 63L) / 64L then r.Pos <- -1
                    previous <- ret
                    j <- j + 1
            if r.Pos < 0 || next <> points then -1 else start

let private guestAbi alias literalLimit m =
    let tag = find m alias
    let blob = find m "__rbt_heap_literals"
    let table = find m "__rbt_functable"
    if m.Entry < 0 || tag = 0 || blob = 0 || table = 0 then false
    else
        let struct (k, entry, length, exported) = symbol m tag
        let struct (section, offset, size, _) = symbol m blob
        let struct (data, first, bytes, _) = symbol m table
        k = 0 && exported && length > 0 && entry = m.Entry &&
        section = 1 && offset = 8 && size + offset = m.Parts.[1].Length && size + offset <= literalLimit && size % 8 = 0 &&
        data = 2 && first = 0 && bytes > 0 && bytes % 8 = 0 && bytes + 8 = m.Parts.[2].Length

// Keep each text section intact (local branches may already be resolved).
// The last two objects are the only providers of external native symbols.
let private prepareObjects single count input =
    let guests = count - 2
    let slotLimit, objectLimit, literalLimit =
        match single with
        | Some _ -> singleFunctions, singleBytes, singleBytes
        | None -> functions, 65536, literalBytes
    if guests < 1 || guests > 16 || (single.IsSome && guests <> 1) then None
    else
        let objects = Array.zeroCreate<Rbo.Object> count
        let text = Array.zeroCreate<int> count
        let gc = Array.zeroCreate<int> count
        let mutable size = 0
        let reserve a n =
            let start = align size a
            size <- start + n
            start
        let mutable valid = true
        for i = 0 to count - 1 do
            let guest = i < guests
            let struct (bytes, first, length) = input i
            if length > objectLimit then valid <- false
            else
                match parseRange bytes first length true (if guest then slotLimit * 8 + 8 else 0) with
                | None -> valid <- false
                | Some m ->
                    objects.[i] <- m
                    let code = m.Parts.[0]
                    if code.Length = 0 then valid <- false
                    elif guest then
                        let alias = match single with Some tag -> tag | None -> identity i
                        if not (guestAbi alias literalLimit m) then valid <- false
                    text.[i] <- reserve (max 16 code.Align) code.Length
                    gc.[i] <- gcStart m guest
                    if gc.[i] < 0 then valid <- false
        if not valid then None
        else
            let tableBytes = if single.IsSome then objects.[0].Parts.[2].Length - 8 else guests * functions * 8
            let table = reserve 4096 tableBytes
            // The size word immediately before each blob fits the preceding
            // slot's padding. Thus the heap template is the guests' rodata,
            // not a second copy of the permanent strings.
            let literalSize = if single.IsSome then objects.[0].Parts.[1].Length - 8 else guests * literalBytes
            let literals = reserve 16 (8 + literalSize) + 8
            let ranges = Array.init objects.Length (fun i ->
                let m = objects.[i]
                let data = m.Parts.[1]
                let ro = if i < guests then literals - 8 + i * literalBytes else reserve data.Align data.Length
                if align ro data.Align <> ro then valid <- false
                let bytes = m.Limit - gc.[i]
                let map = if bytes = 0 then 0 else reserve 8 bytes
                { Text = text.[i]; Length = m.Parts.[0].Length; Rodata = ro; Map = map })
            let stubs = objects.[guests]
            let entry = find stubs "rt_closure_entry"
            if not valid || entry = 0 then None
            else
                let struct (k, off, n, exported) = symbol stubs entry
                if k <> 0 || n = 0 || not exported then None
                else
                    let layout =
                        { Ranges = ranges; Table = table; Literals = literals; LiteralSize = literalSize; Size = align size 4096
                          Entry = text.[guests] + off
                          Initializers = Array.init guests (fun i -> text.[i] + objects.[i].Entry) }
                    Some { Objects = objects; Maps = gc; Layout = layout }

let prepare (inputs: byte[][]) =
    prepareObjects None inputs.Length (fun i -> struct (inputs.[i], 0, inputs.[i].Length))

let prepareSingle alias bytes start (lengths: int[]) =
    let mutable offset = start
    prepareObjects (Some alias) lengths.Length (fun i ->
        let first = offset
        offset <- offset + lengths.[i]
        struct (bytes, first, lengths.[i]))

let private safepoint baseAddr range pc =
    let map = baseAddr + int64 range.Map
    if range.Map = 0 || pc < range.Text || pc >= range.Text + range.Length then false
    else
        let points = map + 28L + int64 (rd32 (map + 12L)) * 28L
        let mutable lo = 0
        let mutable hi = rd32 (map + 16L) - 1
        let mutable found = false
        while lo <= hi && not found do
            let mid = (lo + hi) / 2
            let at = range.Text + rd32 (points + int64 mid * 28L)
            if at < pc then lo <- mid + 1
            elif at > pc then hi <- mid - 1
            else found <- true
        found

let private target plan i source p kind delta =
    let m = plan.Objects.[i]
    let local = lookup m source p
    let mutable owner = i
    let mutable sym = local
    if local = 0 then
        for j = plan.Layout.Initializers.Length to plan.Objects.Length - 1 do
            let runtime = plan.Objects.[j]
            let q = lookup runtime source p
            if q <> 0 then
                let struct (_, _, _, exported) = symbol runtime q
                if exported then
                    owner <- j
                    sym <- if sym = 0 then q else -1
    if sym <= 0 then -1
    else
        let obj = plan.Objects.[owner]
        let struct (k, off, n, _) = symbol obj sym
        let range = plan.Layout.Ranges.[owner]
        if (k <> 0 && not (k = 1 && kind <> 0)) || n = 0 || delta < -(int64 off) ||
           delta >= int64 (obj.Parts.[k].Length - off) then -1
        else (if k = 0 then range.Text else range.Rodata) + off + int delta

let private relocate plan i origin dst =
    let m = plan.Objects.[i]
    let layout = plan.Layout
    let range = layout.Ranges.[i]
    let r = relocations m
    let count = word r
    for j = 0 to count - 1 do
        let ins = word r
        let form = octet r
        let pos = word r
        let kind = octet r
        let p = name r
        let delta = addend r
        let width = if form = 0 then 1 elif form = 3 then 10 else 4
        if r.Pos < 0 || ins < 0 || ins > pos || pos > range.Length - width || form > 3 ||
           (form < 2 && kind <> 0) || (form = 2 && kind <> 1) || (form = 3 && (kind <> 2 || ins <> pos)) then r.Pos <- -1
        else
            let addr =
                if named m.Bytes p "__rbt_functable" then
                    if kind = 0 || delta <> 0L then -1 else layout.Table
                else target plan i m.Bytes p kind delta
            let site = range.Text + pos
            let ret = site + width
            let disp = addr - ret
            if addr < 0 || (named m.Bytes p "gc_collect" && not (safepoint dst range ret)) then r.Pos <- -1
            elif form = 3 then wr64 (dst + int64 site + 2L) (origin + int64 addr)
            elif width = 4 then wr32 (dst + int64 site) disp
            elif disp >= -128 && disp <= 127 then wr8 (dst + int64 site) (disp &&& 255)
            else r.Pos <- -1
    // Only local code may fill this guest's own immutable function slots.
    let slots = word r
    let guest = i < layout.Initializers.Length
    let expected = if guest then m.Parts.[2].Length / 8 - 1 else 0
    if slots <> expected then r.Pos <- -1
    let seen = Array.zeroCreate<bool> expected
    for j = 0 to slots - 1 do
        let section = name r
        let off = word r
        let p = name r
        let delta = addend r
        if r.Pos < 0 || not (named m.Bytes section ".data") || off < 0 || off % 8 <> 0 ||
           off / 8 >= expected || delta <> 0L || seen.[off / 8] then r.Pos <- -1
        else
            let q = lookup m m.Bytes p
            if q = 0 then r.Pos <- -1
            else
                let struct (k, offset, n, _) = symbol m q
                if k <> 0 || n = 0 then r.Pos <- -1
                else
                    seen.[off / 8] <- true
                    wr64 (dst + int64 (layout.Table + i * functions * 8 + off)) (origin + int64 (range.Text + offset))
    r.Pos >= 0

// Both in-place guest loading and the Dinah ELF staging path provide zeroed
// storage. Only successful links may be sealed or executed.
let link plan origin dst =
    let mutable valid = true
    let mutable i = 0
    while valid && i < plan.Objects.Length do
        let m = plan.Objects.[i]
        let range = plan.Layout.Ranges.[i]
        let section k dest =
            let part = m.Parts.[k]
            copyTo m.Bytes part.Start part.Length (dst + int64 dest)
        section 0 range.Text
        section 1 range.Rodata
        if range.Map <> 0 then
            let gc = plan.Maps.[i]
            copyTo m.Bytes gc (m.Limit - gc) (dst + int64 range.Map)
        valid <- relocate plan i origin dst
        i <- i + 1
    valid
