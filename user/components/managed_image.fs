module ManagedImage

open CapRpc
open ManagedLink

// Only the trusted provider can supply native objects. Workers receive a
// reference to the finished image, never a writable handle or a volume.
// Blob/1 is used strictly as a bounded byte reader; TrustedRbo / ManagedLink
// verification remains separate and is never weakened or bypassed.
[<Literal>]
let private maxObjectBytes = 16777216 // 16 MiB bound per managed object

type private Image = { Grant: FrozenBuf; Base: int64; Layout: Layout }

let private readBlobObject (openBlob: string -> Blob.BlobResult<Blob.Blob>) (name: string) : byte[] option =
    match openBlob name with
    | Blob.Err _ -> None
    | Blob.Ok blob ->
        match Blob.readAll blob maxObjectBytes with
        | Blob.Ok bytes -> Some bytes
        | Blob.Err _ -> None

let private loadBlobs (openBlob: string -> Blob.BlobResult<Blob.Blob>) =
    let names = files ()
    let items = Array.zeroCreate<byte[]> names.Length
    let mutable ok = true
    let mutable i = 0
    while ok && i < names.Length do
        match readBlobObject openBlob names.[i] with
        | Some bytes -> items.[i] <- bytes
        | None -> ok <- false
        i <- i + 1
    if not ok then None
    else
        match prepare items with
        | None -> None
        | Some plan ->
            let h = bufAllocPrivate (plan.Layout.Size * 1<bytes>)
            if h = 0 then failwith "managed allocation"
            let code = if bufIsContig h = 1 then int64 (bufAddrPtr h) else 0L
            let grant = if code <> 0L && link plan code code then bufFreeze h else noFrozenBuf
            if grant = noFrozenBuf then
                bufRelease h
                failwith "managed RBO link"
            Some { Grant = grant; Base = code; Layout = plan.Layout }

let private run (channel, (image, provider)) =
    if not (bufFrozenTake image.Grant) then failwith "managed grant"
    let layout = image.Layout
    let bytes = layout.Initializers.Length * literalBytes
    match rtManagedOpen image.Base layout.Literals bytes layout.Initializers with
    | None ->
        bufFrozenRelease image.Grant
        failwith "managed heap"
    | Some heap ->
        // The app's library port and the library's policy port are strong
        // roots in this heap. Never patch shared code to bind an instance.
        let entry = image.Base + int64 layout.Entry
        rtManagedBind heap 1 stdlibRoot
        rtManagedBind heap 2 provider
        let call input =
            let before = rtManagedRoot heap 2
            let count = rtManagedCollections heap
            let result = rtManagedCall heap entry input
            if rtManagedCollections heap <> count + 3L || rtManagedRoot heap 2 = before ||
               rtManagedRoot heap 2 <> rtManagedRoot heap provider || rtManagedRoot heap 1 <> rtManagedRoot heap stdlibRoot then None
            else result
        serve channel (Box.export "Managed/1" "convert" call)
        rtManagedClose heap
        bufFrozenRelease image.Grant

let private exerciseImage image =
    let start provider =
        spawn "managed-app" 0 (heapSize 524288L<bytes>) 131072L<bytes>
            (fun child -> if bufFrozenShare image.Grant child then Some (image, provider) else None)
            (bufFrozenReclaim image.Grant) run
    let check worker n mask =
        let input = n * 0x1020304L
        match byName (remote worker) "convert" (Word input) with
        | Word output when output = (n <<< 32) + (input ^^^ mask) -> ()
        | _ -> failwith "managed call"
    let close worker refs =
        stop worker |> ignore
        awaitRetirement worker
        if bufFrozenRefs image.Grant <> refs then failwith "managed references"
    let first = start 3
    let second = if first.IsSome then start 4 else None
    bufFrozenRelease image.Grant
    match first, second with
    | Some a, Some b ->
        check a 1L 0x35L
        check b 1L 0x5AL
        close a 1
        check b 2L 0x5AL
        close b 0
        putS "[ENV] managed stdlib: moving imports, survivor, unload PASS\n"
    | _ ->
        Option.iter (fun worker -> close worker 0) first
        failwith "managed spawn"

let exerciseBlobs (openBlob: string -> Blob.BlobResult<Blob.Blob>) =
    match loadBlobs openBlob with
    | Some image -> exerciseImage image
    | None -> putS "[ENV] rejected incompatible managed objects\n"

let exercise read =
    exerciseBlobs (fun name -> Blob.Ok (Blob.ofBytes (read name) "application/x-rbt-rbo"))
