module ManagedImage

open CapRpc

// RBM1 is the root provider's trusted x64 link product. Never accept native
// bytes from clients. The private address is valid only under a held grant.
type private Image = { Grant: FrozenBuf; Base: int64; Length: int; Entry: int }

let private load (data: byte[]) =
    let word i = Rbt.Stdlib.BitConverter.ToInt32(data, i)
    if data.Length < 64 || data.Length > 65536 || word 0 <> 0x314D4252 || word 4 <> data.Length then
        failwith "managed header"
    let length = word 8
    let table = word 12
    let patches = word 40
    let endData = 64 + length + 16384
    if length <= 0 || length > data.Length || table <= 0 || table > length - 1024 || word 16 <> 128 ||
       patches < 0 || patches > 16384 || endData + patches * 4 <> data.Length then failwith "managed layout"
    for i = 0 to 4 do
        let offset = word (20 + i * 4)
        if offset < 0 || offset >= table then failwith "managed entry"
    let mutable previous = -8
    for i = 0 to patches - 1 do
        let pos = word (endData + 4 * i)
        if pos < previous + 8 || pos > table - 8 || word (64 + pos) < 0 || word (64 + pos) >= length then
            failwith "managed relocation"
        previous <- pos
    for i = 0 to 127 do
        let target = word (64 + table + 8 * i)
        if target < 0 || target > table then failwith "managed function"
    let h = bufAllocPrivate (data.Length * 1<bytes>)
    if h = 0 || bufIsContig h <> 1 then failwith "managed allocation"
    let p = bufAddrPtr h
    Rt.bytesCopyIn data p
    let code = int64 p + 64L
    for i = 0 to patches - 1 do
        let pos = word (endData + 4 * i)
        Raw.wr64 (code + int64 pos) (code + int64 (word (64 + pos)))
    for i = 0 to 127 do
        let pos = table + 8 * i
        let target = word (64 + pos)
        Raw.wr64 (code + int64 pos) (if target = 0 then 0L else code + int64 target - 1L)
    let grant = bufFreeze h
    if grant = noFrozenBuf then failwith "managed freeze"
    { Grant = grant; Base = code; Length = length; Entry = word 20 }

// Each worker hosts a separate Cheney window. The entry record is outside
// the window: its context and root index are not managed object pointers.
let private run (channel, (image, provider)) =
    if not (bufFrozenTake image.Grant) then failwith "managed grant"
    let pages = 38
    let window = pageAllocContiguousK pages
    if kIsNull window then failwith "managed heap"
    let size = int64 pages * 4096L - 16L
    let record = int64 window + size
    let ctx = Raw.heapWindowInit (int64 window) size (image.Base + int64 image.Length) 16384L 64L 16L
    Raw.wr64 record ctx
    Raw.wr64 (record + 8L) 0L
    for i = 0 to 3 do
        let offset = kRd32 (kptrOf (image.Base - 40L)) (i * 4 * 1<bytes>)
        Raw.callRaw1 (image.Base + int64 offset) ctx |> ignore
        Raw.wr64 (ctx + 168L) 0L // reset outer EntryRBP after <main>
    let roots = Raw.rd64 (ctx - 80L)
    let policy = roots + int64 provider * 8L
    let importSlot = roots + 16L
    Raw.wr64 importSlot (Raw.rd64 policy)
    let call input =
        let before = Raw.rd64 importSlot
        let count = Raw.rd64 (ctx + int64 rtHostGcCount)
        let result = Raw.callRaw3 (image.Base + int64 image.Entry) record input 0L
        if Raw.rd64 (ctx - 168L) <> 0L || Raw.rd64 (ctx + int64 rtHostGcCount) <> count + 3L ||
           Raw.rd64 importSlot = before || Raw.rd64 importSlot <> Raw.rd64 policy then None
        else Some result
    serve channel (Box.export "Managed/1" "convert" call)
    pageFreeContiguousK window (pages * 1<pages>)
    bufFrozenRelease image.Grant

let exercise data =
    let image = load data
    let start provider =
        match spawn "managed-app" 0 (heapSize 524288L<bytes>) 131072L<bytes>
                  (fun child -> if bufFrozenShare image.Grant child then Some (image, provider) else None)
                  (bufFrozenReclaim image.Grant) run with
        | Some worker -> worker
        | None -> failwith "managed spawn"
    let a = start 3
    let b = start 4
    let check worker n mask =
        let input = n * 0x1020304L
        match byName (remote worker) "convert" (Word input) with
        | Word output when output = (n <<< 32) + (input ^^^ mask) -> ()
        | _ -> failwith "managed call"
    let close worker refs =
        stop worker |> ignore
        awaitRetirement worker
        if bufFrozenRefs image.Grant <> refs then failwith "managed references"
    bufFrozenRelease image.Grant
    check a 1L 0x35L
    check b 1L 0x5AL
    close a 1
    check b 2L 0x5AL
    close b 0
    putS "[ENV] managed stdlib: moving imports, survivor, unload PASS\n"
