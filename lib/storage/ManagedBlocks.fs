module ManagedBlocks

open Addr
open Units

// A managed entry can only return a word, not call back into its host. Replay
// the transaction against event-local input pages until all reads are known.
// Only then send its output log, including every fence, in original order.
type private Output = Write of int64 * byte[] | Flush

type Event<'T> = private {
    Scratch: KPtr
    Blocks: int64
    Run: BlockClient.Device -> 'T option
    Pages: ResizeArray<int64 * byte[]>
    mutable Missing: int64
    Log: ResizeArray<Output>
    mutable Sent: int
    mutable Value: 'T option
}

type Step<'T> = Request of int64 | Complete of 'T | Failed

/// The supplied operation must be deterministic and have no effects other
/// than these block requests. It can run again after each page miss.
let start scratch blocks action =
    { Scratch = scratch; Blocks = int64 blocks
      Run = fun device -> match action device with Ok value -> Some value | Error _ -> None
      Pages = ResizeArray<_>(); Missing = -1L; Log = ResizeArray<_>(); Sent = 0; Value = None }

let private read ev id dst =
    let mutable found = false
    let mutable j = ev.Log.Count - 1
    while not found && j >= 0 do
        match ev.Log.[j] with
        | Write (key, bytes) when key = id ->
            Array.blit bytes 0 dst 0 4096
            found <- true
        | _ -> ()
        j <- j - 1
    let mutable i = 0
    while not found && i < ev.Pages.Count do
        let key, bytes = ev.Pages.[i]
        if key = id then
            Array.blit bytes 0 dst 0 4096
            found <- true
        i <- i + 1
    if found then Ok ()
    else
        if ev.Missing < 0L then ev.Missing <- id
        Error BlockClient.IoError

let private send ev =
    if ev.Sent = ev.Log.Count then Complete ev.Value.Value
    else
        let output = ev.Log.[ev.Sent]
        ev.Sent <- ev.Sent + 1
        match output with
        | Flush -> Request (4L <<< 32)
        | Write (id, bytes) ->
            kCopyArrayBytes ev.Scratch bytes 0 4096
            Request ((3L <<< 32) ||| id)

let private replay ev =
    ev.Log.Clear ()
    let device: BlockClient.Device =
        { Capacity = ev.Blocks; BlockSize = 4096; Writable = true; IsLive = fun () -> true
          Read = read ev
          // The writer can reuse a page immediately, e.g. for overflow chains.
          Write = fun id bytes -> ev.Log.Add(Write (id, Array.copy bytes)); Ok ()
          Flush = fun () -> ev.Log.Add Flush; Ok () }
    match ev.Run device with
    | _ when ev.Missing >= 0L -> Request ((2L <<< 32) ||| ev.Missing)
    | None -> Failed
    | Some _ as value ->
        ev.Value <- value
        send ev

let advance ev success =
    if not success then Failed
    elif ev.Sent > 0 then send ev
    else
        if ev.Missing >= 0L then
            let bytes = Array.zeroCreate<byte> 4096
            for i = 0 to 4095 do bytes.[i] <- byte (kRd8 ev.Scratch (i * 1<bytes>))
            ev.Pages.Add((ev.Missing, bytes))
            ev.Missing <- -1L
        replay ev
