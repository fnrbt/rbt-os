/// File-backed Block/1 device with injected write and flush faults. The
/// consumer must #load lib/storage/BlockClient.fs before this file.
module CowFaultDevice

open System
open System.Collections.Generic
open System.IO

let private page = 4096

/// How the armed mutation fails: before its effect, after its whole effect, or
/// part way through a write (a torn flush has no effect). The last two also lose
/// power, and need TrackUnflushed: Lost drops every write since the last
/// successful flush, Latest all but the newest, counting the armed write.
type Fault = Before | After | Torn | Lost | Latest

let private openBacking (image: byte[]) =
    if isNull image || image.Length = 0 || image.Length % page <> 0 then
        invalidArg "image" (sprintf "image must be a nonempty multiple of %d bytes" page)
    let path = Path.Combine(Path.GetTempPath(), "cow-fault-" + Guid.NewGuid().ToString "N" + ".raw")
    // Buffer size 0: every transfer goes straight to the file.
    let file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.DeleteOnClose)
    try
        file.Write(image, 0, image.Length)
        file.Flush true
        file
    with _ ->
        file.Dispose()
        reraise ()

/// A disposable private temp file seeded with `image`. Unflushed writes
/// survive unless TrackUnflushed is on and they are dropped.
type Disk(image: byte[], writable: bool) =
    let file = openBacking image
    let size = image.Length
    let capacity = int64 (size / page)
    let mutable live = true
    let mutable dead = false
    let mutable failAt = -1
    let mutable fault = Before
    let mutable hit = false
    let mutable count = 0
    let mutable writes = 0
    let mutable invalid = 0
    /// Durable contents of each page written since the last successful flush.
    let mutable undo : Dictionary<int64, byte[]> option = None
    let mutable latest = -1L

    let isLive () = live && not dead

    let readAt (offset: int64) (data: byte[]) =
        file.Position <- offset
        file.ReadExactly(data, 0, data.Length)

    let putAt (offset: int64) (data: byte[]) =
        file.Position <- offset
        file.Write(data, 0, data.Length)

    /// `offset` is page aligned; `data` may be a prefix of the page.
    let writeAt (offset: int64) (data: byte[]) =
        match undo with
        | Some pages ->
            // An overwrite keeps the first, durable, original.
            if not (pages.ContainsKey offset) then
                let original = Array.zeroCreate<byte> page
                readAt offset original
                pages.Add(offset, original)
            latest <- offset
        | None -> ()
        putAt offset data

    let flush () =
        file.Flush true
        undo |> Option.iter (fun pages -> pages.Clear())

    let drop keepLatest =
        match undo with
        | None -> invalidOp "unflushed writes are not tracked"
        | Some pages ->
            for KeyValue(offset, original) in pages do
                if not (keepLatest && offset = latest) then putAt offset original
            pages.Clear()

    let reject error : Result<unit, BlockClient.BlockError> =
        invalid <- invalid + 1
        Error error

    let check index (data: byte[]) : Result<unit, BlockClient.BlockError> =
        if not (isLive ()) then Error BlockClient.Revoked
        elif isNull data || data.Length <> page then reject BlockClient.InvalidArg
        elif index < 0L || index >= capacity then reject BlockClient.OutOfBounds
        else Ok ()

    let mutate effect torn reordered : Result<unit, BlockClient.BlockError> =
        let index = count
        count <- count + 1
        if index = failAt then
            hit <- true
            dead <- true
            match fault with
            | Before -> ()
            | After -> effect ()
            | Torn -> torn ()
            | Lost -> drop false
            | Latest -> reordered ()
            Error BlockClient.IoError
        else
            effect ()
            Ok ()

    /// Write a prefix ending midway through the changed bytes. A single changed
    /// byte cannot be split, so it lands whole.
    let tear offset (data: byte[]) =
        let old = Array.zeroCreate<byte> page
        readAt offset old
        let differs i = old.[i] <> data.[i]
        match Seq.tryFind differs (seq { 0 .. page - 1 }) with
        | None -> ()
        | Some first ->
            let last = Seq.find differs (seq { page - 1 .. -1 .. 0 })
            writeAt offset (Array.take (first + (last - first) / 2 + 1) data)

    /// False after revocation or an injected fault; a faulted disk stays dead.
    member _.Live with get () = isLive () and set value = live <- value
    /// Writes and flushes attempted since construction or Arm.
    member _.Count : int = count
    /// The writes among Count.
    member _.Writes : int = writes
    /// Malformed, out-of-bounds or read-only-violating requests, ever.
    member _.Invalid : int = invalid
    /// Whether the armed fault has fired.
    member _.Hit : bool = hit

    /// Start remembering what unflushed writes replace. Call on a new disk.
    member _.TrackUnflushed() =
        if count > 0 then invalidOp "the disk has already been written or flushed"
        undo <- Some(Dictionary())
    /// Tracked pages written since the last successful flush.
    member _.Unflushed : int = match undo with Some pages -> pages.Count | None -> 0
    /// Lose power now: restore every tracked page.
    member _.DropUnflushed() = drop false

    /// Fail the zero-based `index`th mutation from now; negative disarms.
    /// Tracked unflushed writes stay unflushed.
    member _.Arm(index: int, kind: Fault) =
        if undo.IsNone && (kind = Lost || kind = Latest) then invalidOp "unflushed writes are not tracked"
        failAt <- index
        fault <- kind
        hit <- false
        count <- 0
        writes <- 0

    /// Current raw file contents, readable even when the device is dead.
    member _.Image() : byte[] =
        if file.Length <> int64 size then failwithf "backing file is %d bytes, expected %d" file.Length size
        let data = Array.zeroCreate<byte> size
        readAt 0L data
        data

    member _.Device : BlockClient.Device =
        { Capacity = capacity
          BlockSize = page
          Writable = writable
          IsLive = isLive
          Read = fun index data ->
            match check index data with
            | Error e -> Error e
            | Ok () ->
                readAt (index * int64 page) data
                Ok ()
          Write = fun index data ->
            match check index data with
            | Error e -> Error e
            | Ok () when not writable -> reject BlockClient.Denied
            | Ok () ->
                let offset = index * int64 page
                writes <- writes + 1
                let write () = writeAt offset data
                mutate write (fun () -> tear offset data) (fun () -> write (); drop true)
          Flush = fun () ->
            if not (isLive ()) then Error BlockClient.Revoked
            elif not writable then reject BlockClient.Denied
            else mutate flush ignore (fun () -> drop true) }

    interface IDisposable with
        member _.Dispose() = file.Dispose()

/// Run one mutation cleanly, again losing whatever it left unflushed, then once per (write or flush, fault) pair, each
/// from the same seed. `prepare` sets up and returns the mutation, which reports
/// success. `check` gets a new disk holding the resulting image: true demands
/// the new state, false permits the old or the new one.
let sweep (what: string) (image: byte[]) (prepare: Disk -> (unit -> bool)) (check: bool -> Disk -> unit) : unit =
    let seed = Array.copy image

    let labelled label action =
        try action ()
        with e -> raise (Exception(sprintf "%s: %s: %s" what label e.Message, e))

    let requireValid (disk: Disk) =
        if disk.Invalid <> 0 then failwithf "%d invalid block requests" disk.Invalid

    let reopen succeeded raw =
        use disk = new Disk(raw, true)
        check succeeded disk
        requireValid disk

    /// Returns the mutation count and the raw image left behind.
    let run index fault =
        let powerLoss = (fault = Lost || fault = Latest)
        use disk = new Disk(seed, true)
        if powerLoss then disk.TrackUnflushed()
        let mutation = prepare disk
        if disk.Unflushed <> 0 then failwithf "setup left %d pages unflushed" disk.Unflushed
        disk.Arm(index, fault)
        let succeeded = mutation ()
        requireValid disk
        if index < 0 then
            if not succeeded then failwith "mutation failed without a fault"
            if disk.Writes = 0 then failwith "mutation wrote nothing"
            if powerLoss then disk.DropUnflushed()
        else
            if not disk.Hit then failwithf "fault not reached in %d mutations" disk.Count
            if succeeded then failwith "mutation reported success despite the fault"
        disk.Count, disk.Image()

    let count =
        labelled "no fault" (fun () ->
            let count, raw = run -1 Before
            reopen true raw
            count)
    labelled "no fault, unflushed writes lost" (fun () -> run -1 Lost |> snd |> reopen true)
    for index in 0 .. count - 1 do
        for fault in [ Before; After; Torn; Lost; Latest ] do
            labelled (sprintf "%A at mutation %d of %d" fault index count) (fun () ->
                let _, raw = run index fault
                reopen false raw)
