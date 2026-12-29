module BlockGeom

// Attenuate or join BlockClient devices. Capacity, start, count and index are
// all in blocks. Every operation fails with Revoked once any parent is dead;
// other parent errors pass through unchanged. Read and Write buffers must be
// exactly BlockSize bytes; null, short and oversized ones fail with InvalidArg.
//
// These views confine access but do not make it exclusive. The caller must
// ensure that concat parents, and views with independent writers, have disjoint
// backing storage: a Device has no identity by which to detect aliases.
open BlockClient

let private maxInt64 = 9223372036854775807L

let private validate (device: Device) =
    if not (device.IsLive ()) then Error Revoked
    elif device.Capacity <= 0L || device.BlockSize <= 0 then Error InvalidArg
    else Ok ()

let private checkTransfer live allowed capacity blockSize (index: int64) (buffer: byte[]) =
    if not live then Error Revoked
    elif not allowed then Error Denied
    elif isNull buffer || buffer.Length <> blockSize then Error InvalidArg
    elif index < 0L || index >= capacity then Error OutOfBounds
    else Ok ()

// The range is already validated, so start + index cannot overflow.
let private window (parent: Device) (start: int64) (count: int64) writable : Device =
    { Capacity = count
      BlockSize = parent.BlockSize
      Writable = writable
      IsLive = parent.IsLive
      Read = fun index dst ->
          match checkTransfer (parent.IsLive ()) true count parent.BlockSize index dst with
          | Error e -> Error e
          | Ok () -> parent.Read (start + index) dst
      Write = fun index src ->
          match checkTransfer (parent.IsLive ()) writable count parent.BlockSize index src with
          | Error e -> Error e
          | Ok () -> parent.Write (start + index) src
      Flush = fun () ->
          if not (parent.IsLive ()) then Error Revoked
          elif not writable then Error Denied
          else parent.Flush () }

/// Expose blocks [start, start + count) of parent, renumbered from zero.
/// Flush covers the whole parent, not just the slice, and is denied, like
/// writes, if the parent is not writable.
let slice (parent: Device) (start: int64) (count: int64) : Result<Device, BlockError> =
    match validate parent with
    | Error e -> Error e
    | Ok () ->
        if count <= 0L then Error InvalidArg
        elif start < 0L || start >= parent.Capacity || count > parent.Capacity - start then
            Error OutOfBounds
        else Ok (window parent start count parent.Writable)

/// Deny writes and Flush, matching BlockCap.attenuateReadOnly.
let readOnly (parent: Device) : Result<Device, BlockError> =
    match validate parent with
    | Error e -> Error e
    | Ok () -> Ok (window parent 0L parent.Capacity false)

let private allLive (parents: Device[]) =
    let mutable live = true
    let mutable i = 0
    while live && i < parents.Length do
        live <- parents.[i].IsLive ()
        i <- i + 1
    live

let private allWritable (parents: Device[]) =
    let mutable writable = true
    let mutable i = 0
    while writable && i < parents.Length do
        writable <- parents.[i].Writable
        i <- i + 1
    writable

// Validate every parent and return the total capacity.
let private measure (parents: Device[]) : Result<int64, BlockError> =
    if parents.Length = 0 then Error InvalidArg
    else
        let mutable result = Ok 0L
        let mutable i = 0
        while i < parents.Length do
            let parent = parents.[i]
            match result with
            | Error _ -> i <- parents.Length
            | Ok total ->
                result <-
                    match validate parent with
                    | Error e -> Error e
                    | Ok () ->
                        if parent.BlockSize <> parents.[0].BlockSize
                           || parent.Capacity > maxInt64 - total then Error InvalidArg
                        else Ok (total + parent.Capacity)
                i <- i + 1
        result

// The index is below the total capacity, so a parent always contains it.
let private transfer (parents: Device[]) write (index: int64) (buffer: byte[]) =
    let mutable i = 0
    let mutable local = index
    while local >= parents.[i].Capacity do
        local <- local - parents.[i].Capacity
        i <- i + 1
    if write then parents.[i].Write local buffer
    else parents.[i].Read local buffer

// The caller has checked that all parents are live. Recheck only the current one
// before its fence, since it can die during an earlier one; this stays linear.
let private flushAll (parents: Device[]) : Result<unit, BlockError> =
    let mutable result = Ok ()
    let mutable i = 0
    while i < parents.Length do
        result <- if parents.[i].IsLive () then parents.[i].Flush () else Error Revoked
        match result with
        | Ok () -> i <- i + 1
        | Error _ -> i <- parents.Length
    result

/// Join parents end to end in array order. Writable only if every parent is;
/// otherwise writes and Flush are denied and no parent is flushed.
///
/// Flush visits parents in order and stops at the first failure. Earlier
/// parents may then be durable while later ones were never flushed, so an Error
/// means durability is unknown for the whole device. Writes to different
/// parents have no mutual order without a successful Flush between them.
let concat (parents: Device[]) : Result<Device, BlockError> =
    // Snapshot first, so the caller cannot swap in an unvalidated device.
    let parents = Array.copy parents
    match measure parents with
    | Error e -> Error e
    | Ok capacity ->
        let blockSize = parents.[0].BlockSize
        let writable = allWritable parents
        Ok { Capacity = capacity
             BlockSize = blockSize
             Writable = writable
             IsLive = fun () -> allLive parents
             Read = fun index dst ->
                 match checkTransfer (allLive parents) true capacity blockSize index dst with
                 | Error e -> Error e
                 | Ok () -> transfer parents false index dst
             Write = fun index src ->
                 match checkTransfer (allLive parents) writable capacity blockSize index src with
                 | Error e -> Error e
                 | Ok () -> transfer parents true index src
             Flush = fun () ->
                 if not (allLive parents) then Error Revoked
                 elif not writable then Error Denied
                 else flushAll parents }
