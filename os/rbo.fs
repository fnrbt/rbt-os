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
let private limit = 16777216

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

let symbolFlagExported = 1uy
let symbolFlagNoAllocSysV = 2uy
let symbolFlagNoAllocSysVHelper = 4uy

let moduleFlagPurePic = 1
let gotKindSymbolAddr = 0
let gotKindDynFuncBase = 1
let gotKindDynLitBase = 2
let gotKindCallerSlot = 3

let private symbols r version (parts: Section[]) (table: int[]) managed =
    let mutable entry = -1
    let mutable i = 0
    while i < table.Length / 2 && r.Pos >= 0 do
        let p = name r
        let k = section r.Input (name r)
        let off = word r
        let size = word r
        let flags = octet r
        let a = if version >= 2 then word r else 0
        let flagsOk =
            if version < 3 then flags <= 1
            else flags = 0 || flags = 1 || flags = 3 || flags = 4 || flags = 5
        if r.Pos < 0 || k < 0 || off < 0 || size < 0 || off > parts.[k].Length - size ||
           not flagsOk || not (alignment a) || a > parts.[k].Align || align off a <> off ||
           (not managed && size > 0 && named r.Input p "__rbt_heap_literals") then r.Pos <- -1
        else
            let index = slot r.Input r.Input table p
            if table.[index] <> 0 then r.Pos <- -1
            else table.[index] <- p
            if (flags &&& 1) <> 0 && named r.Input p "<main>" then
                if k <> 0 || size = 0 then r.Pos <- -1 else entry <- off
        i <- i + 1
    entry

type Object =
    { Bytes: byte[]; Parts: Section[]; Symbols: int[]; Entry: int; Relocs: int; Limit: int
      Version: int; Flags: int; RoOffset: int; GotOffset: int }

let isPurePic (m: Object) = (m.Flags &&& moduleFlagPurePic) <> 0

// A bundle's objects share the input array. Keep all offsets absolute but
// constrain every read (including a malformed tail) to this object's slice.
let parseRange (input: byte[]) start length managed maxData =
    let valid = start >= 0 && length >= 0 && start <= input.Length - length
    let r = { Input = input; Pos = (if valid then start else -1); Limit = start + length }
    let magic = word r
    let magic2 = word r
    let version = word r
    let arch = word r
    let versionOk =
        version = 1 || version = 2 || version = 3 || (version = 4 && managed)
    if magic <> 0x41544252 || magic2 <> 0x314D544F || not versionOk || arch <> 0 then None
    else
        let flags, roOff, gotOff =
            if version = 4 then
                let f = word r
                let ro = word r
                let got = word r
                f, ro, got
            else
                0, 0, 0
        let v4HeaderOk =
            version < 4 ||
            (flags = moduleFlagPurePic && roOff > 0 && roOff % 4096 = 0 &&
             gotOff >= roOff && gotOff % 4096 = 0)
        if not v4HeaderOk || word r <> 3 then None
        else
            let parts = sections r (if managed then length else limit) maxData
            let v4LayoutOk =
                version < 4 ||
                (r.Pos >= 0 && parts.[0].Length > 0 &&
                 roOff = align (max 1 parts.[0].Length) 4096 &&
                 gotOff = align (roOff + parts.[1].Length) 4096)
            let count = word r
            // Even a v1 symbol with a one-byte name takes at least 23 bytes.
            if not v4LayoutOk || r.Pos < 0 || count <= 0 || count > (r.Limit - r.Pos) / 23 then None
            else
                let table = Array.zeroCreate<int> (2 * count)
                let entry = symbols r version parts table managed
                // Pure-PIC v4 modules MUST carry zero .text relocations.
                let v4ZeroRelocs =
                    version < 4 || (r.Pos >= 0 && r.Pos <= r.Limit - 4 && wordAt input r.Pos = 0)
                if r.Pos < 0 || not v4ZeroRelocs then None
                else
                    Some
                        { Bytes = input
                          Parts = parts
                          Symbols = table
                          Entry = entry
                          Relocs = r.Pos
                          Limit = r.Limit
                          Version = version
                          Flags = flags
                          RoOffset = roOff
                          GotOffset = gotOff }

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
    struct (section b sec, wordAt b off, wordAt b (off + 4), (b.[off+8] &&& symbolFlagExported) <> 0uy)

let symbolFlags m p : byte =
    let b = m.Bytes
    let sec = p + 4 + wordAt b p
    let off = sec + 4 + wordAt b sec
    b.[off + 8]

let isNoAllocSysV m p : bool =
    (symbolFlags m p &&& symbolFlagNoAllocSysV) <> 0uy

let isNoAllocSysVHelper m p : bool =
    (symbolFlags m p &&& symbolFlagNoAllocSysVHelper) <> 0uy

let symbolName m p : string =
    let b = m.Bytes
    let n = wordAt b p
    let chars = Array.zeroCreate<char> n
    for i = 0 to n - 1 do
        chars.[i] <- char (int b.[p + 4 + i])
    System.String(chars)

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

type ForeignImage =
    { TextVa: int64
      TextBytes: byte[]
      RodataVa: int64
      RodataBytes: byte[]
      Exports: (string * int64)[] }

let private maxForeignData = 4 * 1024 * 1024

let private putByte32 (buf: byte[]) i (v: int) =
    buf.[i] <- byte (v &&& 0xFF)
    buf.[i + 1] <- byte ((v >>> 8) &&& 0xFF)
    buf.[i + 2] <- byte ((v >>> 16) &&& 0xFF)
    buf.[i + 3] <- byte ((v >>> 24) &&& 0xFF)

/// Link ONLY the compiler-verified `NoAllocSysV` transitive closure from a shared
/// `RBTAOTM1` v3 object at virtual address `baseVa`. Managed symbols, `.data`
/// references, `__rbt_heap_literals` references, and external/undefined symbols
/// are mechanically refused. Bytes of unreachable managed code are filled with
/// `0xCC` (INT3).
let linkForeign (input: byte[]) (baseVa: int64) : ForeignImage option =
    if baseVa <= 0L || baseVa % 4096L <> 0L then None
    else
        match parse input true maxForeignData with
        | None -> None
        | Some m when isPurePic m -> None
        | Some m ->
            let parts = m.Parts
            // Collect all .text symbols and all NoAllocSysV roots.
            let roots = ResizeArray<int>()
            let textSyms = ResizeArray<struct (int * int * int)>() // (symRec, off, size)
            for i = 0 to m.Symbols.Length - 1 do
                let p = m.Symbols.[i]
                if p <> 0 then
                    let struct (k, off, sz, _) = symbol m p
                    if k = 0 && sz > 0 then
                        textSyms.Add(struct (p, off, sz))
                        if isNoAllocSysV m p then
                            roots.Add p
            if roots.Count = 0 then None
            else
                // Parse all .text relocations up front (syntax/bounds check).
                let r = relocations m
                let relocCount = word r
                if r.Pos < 0 || relocCount < 0 || relocCount > parts.[0].Length then None
                else
                    let allRelocs = Array.zeroCreate<struct (int * int * int * int * int * int64)> relocCount
                    let mutable i = 0
                    while i < relocCount && r.Pos >= 0 do
                        let instr = word r
                        let form = octet r
                        let site = word r
                        let kind = octet r
                        let targetName = name r
                        let add = addend r
                        allRelocs.[i] <- struct (instr, form, site, kind, targetName, add)
                        i <- i + 1
                    if r.Pos < 0 then None
                    else
                        let findOwner (site: int) =
                            let mutable found = 0
                            let mutable j = 0
                            while found = 0 && j < textSyms.Count do
                                let struct (p, off, sz) = textSyms.[j]
                                if site >= off && site < off + sz then found <- p
                                j <- j + 1
                            found
                        let symCount = m.Symbols.Length
                        let visitedText = Array.create symCount false
                        let visitedRo = Array.create symCount false
                        let symSlotIndex (p: int) =
                            let mutable idx = -1
                            let mutable j = 0
                            while idx < 0 && j < symCount do
                                if m.Symbols.[j] = p then idx <- j
                                j <- j + 1
                            idx
                        let queue = ResizeArray<int>()
                        let closureTextSyms = ResizeArray<int>()
                        let closureRoSyms = ResizeArray<int>()
                        let mutable valid = true
                        for i = 0 to textSyms.Count - 1 do
                            let struct (p, _, _) = textSyms.[i]
                            if isNoAllocSysV m p || isNoAllocSysVHelper m p then
                                let idx = symSlotIndex p
                                if idx < 0 then valid <- false
                                elif not visitedText.[idx] then
                                    visitedText.[idx] <- true
                                    queue.Add p
                                    closureTextSyms.Add p
                        let closureRelocs = ResizeArray<struct (int * int * int * int * int * int64)>()
                        let mutable qHead = 0
                        while valid && qHead < queue.Count do
                            let cur = queue.[qHead]
                            qHead <- qHead + 1
                            let struct (_, curOff, curSz, _) = symbol m cur
                            for ri = 0 to allRelocs.Length - 1 do
                                let struct (instr, form, site, kind, targetName, add) = allRelocs.[ri]
                                if site >= curOff && site < curOff + curSz then
                                    let width = if form = 0 then 1 else 4
                                    if findOwner site <> cur || instr < curOff || instr > site || site > curOff + curSz - width ||
                                       form > 2 || kind > 1 || (form = 0 && kind <> 0) then
                                        valid <- false
                                    else
                                        let targetSym = lookup m m.Bytes targetName
                                        if targetSym = 0 ||
                                           named m.Bytes targetSym "__rbt_heap_literals" ||
                                           named m.Bytes targetSym "__rbt_heap_literals_size" then
                                            valid <- false
                                        else
                                            let struct (tk, tOff, _, _) = symbol m targetSym
                                            if (tk <> 0 && not (tk = 1 && kind = 1)) ||
                                               add < -(int64 tOff) || add >= int64 (parts.[tk].Length - tOff) then
                                                valid <- false
                                            else
                                                let tIdx = symSlotIndex targetSym
                                                if tIdx < 0 then valid <- false
                                                elif tk = 0 then
                                                    if not visitedText.[tIdx] then
                                                        visitedText.[tIdx] <- true
                                                        queue.Add targetSym
                                                        closureTextSyms.Add targetSym
                                                else
                                                    if not visitedRo.[tIdx] then
                                                        visitedRo.[tIdx] <- true
                                                        closureRoSyms.Add targetSym
                                                closureRelocs.Add(struct (instr, form, site, kind, targetSym, add))
                        if not valid then None
                        else
                            let textLen = align (max 1 parts.[0].Length) 4096
                            if textLen > limit then None
                            else
                                let textBytes = Array.create textLen 0xCCuy
                                for j = 0 to closureTextSyms.Count - 1 do
                                    let struct (_, off, sz, _) = symbol m closureTextSyms.[j]
                                    for b = 0 to sz - 1 do
                                        textBytes.[off + b] <- input.[parts.[0].Start + off + b]
                                let roBytes, roVa =
                                    if closureRoSyms.Count = 0 then [||], 0L
                                    else
                                        let roLen = align (max 1 parts.[1].Length) 4096
                                        let buf = Array.zeroCreate<byte> roLen
                                        for j = 0 to closureRoSyms.Count - 1 do
                                            let struct (_, off, sz, _) = symbol m closureRoSyms.[j]
                                            for b = 0 to sz - 1 do
                                                buf.[off + b] <- input.[parts.[1].Start + off + b]
                                        buf, baseVa + int64 textLen
                                let mutable patchOk = true
                                for j = 0 to closureRelocs.Count - 1 do
                                    if patchOk then
                                        let struct (_, form, site, _, targetSym, add) = closureRelocs.[j]
                                        let struct (tk, tOff, _, _) = symbol m targetSym
                                        let width = if form = 0 then 1 else 4
                                        let targetVa = (if tk = 0 then baseVa else roVa) + int64 tOff + add
                                        let delta = targetVa - (baseVa + int64 (site + width))
                                        if width = 4 then
                                            if delta < -2147483648L || delta > 2147483647L then patchOk <- false
                                            else putByte32 textBytes site (int delta)
                                        else
                                            if delta < -128L || delta > 127L then patchOk <- false
                                            else textBytes.[site] <- byte (int delta &&& 0xFF)
                                if not patchOk then None
                                else
                                    let exports =
                                        Array.init roots.Count (fun j ->
                                            let p = roots.[j]
                                            let struct (_, off, _, _) = symbol m p
                                            symbolName m p, baseVa + int64 off)
                                    Some
                                        { TextVa = baseVa
                                          TextBytes = textBytes
                                          RodataVa = roVa
                                          RodataBytes = roBytes
                                          Exports = exports }
