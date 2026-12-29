// Run by scripts/storage/test_jfs2.py, which makes the images in DIR and checks
// the results: dotnet fsi --exec scripts/storage/test_jfs2.fsx DIR
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/Jfs2.fs"

open System
open System.IO
open System.Text

let ok what (result: Result<'a, Jfs2.ErrorCode>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "%s: unexpected %A" what e

let refused what want (result: Result<'a, Jfs2.ErrorCode>) =
    match result with
    | Error e when e = want -> ()
    | Error e -> failwithf "%s: expected %A, got %A" what want e
    | Ok _ -> failwithf "%s: expected %A, got success" what want

let same what expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" what expected actual

let sameBytes what (expected: byte[]) (actual: byte[]) =
    same (what + " length") expected.Length actual.Length
    let mutable i = 0
    while i < expected.Length && expected.[i] = actual.[i] do i <- i + 1
    if i < expected.Length then failwithf "%s: byte %d is %d, expected %d" what i actual.[i] expected.[i]

let ascii (s: string) = Encoding.ASCII.GetBytes s
let pattern n salt = Array.init n (fun i -> byte ((i * 31 + salt * 17 + (i >>> 11)) &&& 255))
let zeros n = Array.zeroCreate<byte> n
let ones n = Array.create n 0xFFuy

// ---- Device: a volatile write cache in front of durable blocks ----

type Disk(image: byte[], blockSize: int) =
    let latest = Array.copy image
    let durable = Array.copy image
    let mutable newest = -1
    let mutable cut = false
    let bounds (block: int64) (data: byte[]) =
        if data.Length <> blockSize || block < 0L || block >= int64 (image.Length / blockSize) then
            failwithf "malformed transfer of %d bytes at block %d" data.Length block
        int block * blockSize
    member val Live = true with get, set
    member val Writes = 0 with get, set
    member val Flushes = 0 with get, set
    /// Power is lost right after this many writes.
    member val PowerAfter = Int32.MaxValue with get, set
    /// The flush with this number fails and orders nothing.
    member val FailFlush = 0 with get, set
    /// Writes to this block land but report failure.
    member val LostAck = -1L with get, set
    /// Whether an operation was attempted after the power loss.
    member _.Cut = cut
    member _.Latest = latest
    member _.Flushed = durable
    /// Flushed writes plus only the most recent unflushed one.
    member _.FlushedAndNewest =
        let result = Array.copy durable
        if newest >= 0 then Array.blit latest newest result newest blockSize
        result
    member disk.Arm powerAfter =
        disk.Writes <- 0
        disk.Flushes <- 0
        disk.PowerAfter <- powerAfter
    member disk.Device : BlockClient.Device =
        let dead () =
            if disk.Writes >= disk.PowerAfter then cut <- true
            cut
        { Capacity = int64 (image.Length / blockSize)
          BlockSize = blockSize
          Writable = true
          IsLive = fun () -> disk.Live
          Read = fun block data ->
            let at = bounds block data
            if not disk.Live then Error BlockClient.Revoked
            else
                Array.blit latest at data 0 blockSize
                Ok ()
          Write = fun block data ->
            let at = bounds block data
            if not disk.Live then Error BlockClient.Revoked
            elif dead () then Error BlockClient.IoError
            else
                Array.blit data 0 latest at blockSize
                newest <- at
                disk.Writes <- disk.Writes + 1
                if block = disk.LostAck then Error BlockClient.IoError else Ok ()
          Flush = fun () ->
            disk.Flushes <- disk.Flushes + 1
            if not disk.Live then Error BlockClient.Revoked
            elif dead () || disk.Flushes = disk.FailFlush then Error BlockClient.IoError
            else
                Array.blit latest 0 durable 0 latest.Length
                newest <- -1
                Ok () }

// ---- Volumes: 1024 sectors, as in the driver ----

let mapStart, pool, sectors = 194, 195, 1024
let ioError = Jfs2.Storage BlockClient.IoError
let revoked = Jfs2.Storage BlockClient.Revoked

let openDisk (disk: Disk) = Jfs2.openVolume disk.Device Jfs2.anyRoom

/// Recover, prove ownership, then activate.
let mount (disk: Disk) =
    match ok "recover" (Jfs2.recover disk.Device Jfs2.anyRoom) with
    | None -> failwith "recover: volume is blank"
    | Some v ->
        ok "audit" (Jfs2.audit v true)
        ok "activate" (Jfs2.activate v)
        v

let blank blockSize =
    let disk = Disk(zeros (sectors * 512), blockSize)
    ok "format" (Jfs2.format disk.Device)
    disk

let create v name = ok ("create " + name) (Jfs2.create v Jfs2.RootId (ascii name) Jfs2.FileKind)
let lookup v name = ok ("lookup " + name) (Jfs2.lookup v Jfs2.RootId (ascii name))
let size v id = (ok "stat" (Jfs2.stat v id)).Size
let tryWrite v id offset (data: byte[]) = Jfs2.write v id offset (int64 data.Length) (Jfs2.ofArray data)
let write v id offset (data: byte[]) = same "bytes written" (int64 data.Length) (ok "write" (tryWrite v id offset data))
let truncate v id length = ok "truncate" (Jfs2.truncate v id length)

/// Up to `count` bytes. The buffer starts dirty, so an unfilled hole shows.
let readAt v id offset count =
    let bytes = Array.create count 0xAAuy
    let n = ok "read" (Jfs2.read v id offset (int64 count) (Jfs2.toArray bytes))
    Array.sub bytes 0 (int n)

let contents v name =
    let id = lookup v name
    readAt v id 0L (int (size v id))

/// Each operation must be refused with `want` and leave the medium alone.
let refusedUntouched what want (disk: Disk) (operations: (unit -> Result<unit, Jfs2.ErrorCode>) list) =
    let before = Array.copy disk.Latest
    operations |> List.iteri (fun i operation -> refused $"{what} #{i}" want (operation ()))
    sameBytes (what + ": medium") before disk.Latest

let everyOperation v id : (unit -> Result<unit, Jfs2.ErrorCode>) list =
    [ fun () -> Jfs2.stat v id |> Result.map ignore
      fun () -> Jfs2.read v id 0L 10L (Jfs2.toArray (zeros 10)) |> Result.map ignore
      fun () -> tryWrite v id 0L (ones 10) |> Result.map ignore
      fun () -> Jfs2.create v Jfs2.RootId (ascii "later") Jfs2.FileKind |> Result.map ignore
      fun () -> Jfs2.truncate v id 0L
      fun () -> Jfs2.sync v ]

// ---- Images shared with the driver ----

let folder = Array.last fsi.CommandLineArgs
let input name = File.ReadAllBytes(Path.Combine(folder, name + ".img"))
let save name (bytes: byte[]) = File.WriteAllBytes(Path.Combine(folder, name + ".img"), bytes)
let saveOutput name (disk: Disk) =
    sameBytes (name + ": unflushed changes") disk.Latest disk.Flushed
    save (name + ".out") disk.Latest

let standard () =
    let disk = Disk(input "standard", 512)
    let v = mount disk
    let original = pattern 17019 1
    sameBytes "radix.dat" original (contents v "radix.dat")
    sameBytes "empty.dat" [||] (contents v "empty.dat")
    write v (lookup v "radix.dat") 16380L (pattern 1000 2)
    let added = pattern 20000 5
    ok "replace" (Jfs2.replace v Jfs2.RootId (ascii "new.dat") 20000L (Jfs2.ofArray added)) |> ignore
    let check v =
        sameBytes "patched" (Array.append (Array.sub original 0 16380) (pattern 1000 2)) (contents v "radix.dat")
        sameBytes "new.dat" added (contents v "new.dat")
    check v
    saveOutput "standard" disk
    check (mount (Disk(disk.Flushed, 512)))

let recovery () =
    let check v =
        sameBytes "recovered attribute" (ascii "committed before checkpoint")
            (ok "attribute" (Jfs2.getAttribute v Jfs2.RootId (ascii "user.recovery")))
    let disk = Disk(input "recovery", 512)
    check (mount disk)
    saveOutput "recovery" disk
    // Recovery may itself lose power anywhere, and must then be repeatable.
    let rec cutAfter k =
        let disk = Disk(input "recovery", 512)
        disk.Arm k
        let result = openDisk disk
        for image in [ disk.Latest; disk.FlushedAndNewest; disk.Flushed ] do check (mount (Disk(image, 512)))
        if not disk.Cut then ok "uninterrupted recovery" result |> ignore
        else
            if Result.isOk result then failwithf "recovery cut after %d writes reported success" k
            cutAfter (k + 1)
    cutAfter 0

let invalid () =
    let disk = Disk(input "invalid", 512)
    refused "invalid redo" Jfs2.Journal (openDisk disk)
    saveOutput "invalid" disk

// These volumes hold allocated but unowned objects, which an audit rejects.
let exhausted () =
    for name, parts in [ "full", 0; "nearfull", 6 ] do
        let disk = Disk(input name, 512)
        let v = ok name (openDisk disk)
        let id = create v "nvme.dat"
        let data = pattern 6000 7
        for i in 0 .. parts - 1 do write v id (int64 i * 1000L) (Array.sub data (i * 1000) 1000)
        let extra = if parts = 0 then 1 else 1000
        refusedUntouched name Jfs2.Full disk
            [ fun () -> tryWrite v id (int64 parts * 1000L) (ones extra) |> Result.map ignore ]
        sameBytes name (Array.sub data 0 (parts * 1000)) (contents v "nvme.dat")
        saveOutput name disk

let crash mode (survivor: Disk -> byte[]) =
    let rec cutAfter k =
        let disk = Disk(input "crash", 512)
        let v = mount disk
        let id = lookup v "crash.dat"
        ok "sync" (Jfs2.sync v)
        disk.Arm k
        let result = tryWrite v id 0L (pattern 3000 4)
        let raw = survivor disk
        save $"crash-{mode}-%03d{k}" raw
        let healthy = Disk(raw, 512)
        mount healthy |> ignore
        save $"recovered-{mode}-%03d{k}" healthy.Flushed
        if not disk.Cut then same "uninterrupted write" 3000L (ok "uninterrupted write" result)
        else
            match result with
            | Error e when e = ioError || e = Jfs2.Uncertain -> ()
            | other -> failwithf "%s: write cut after %d sectors gave %A" mode k other
            cutAfter (k + 1)
    cutAfter 0

// ---- Behaviour checked here only ----

let sparse blockSize =
    let disk = blank blockSize
    let v = mount disk
    let id = create v "sparse"
    let far = 5L * 1024L * 1024L * 1024L + 123L
    let data = pattern 1000 1
    write v id far data
    write v id (far + 505L) (ones 10)     // crosses a sector boundary
    write v id 0L (ascii "head")
    Array.blit (ones 10) 0 data 505 10
    let check v =
        same "sparse size" (far + 1000L) (size v id)
        sameBytes "patched far data" data (readAt v id far 2000)
        sameBytes "hole before far data" (zeros 600) (readAt v id (far - 600L) 600)
        sameBytes "offset modulo 4 GiB" (zeros 1000) (readAt v id (far - 0x100000000L) 1000)
        sameBytes "head" (Array.append (ascii "head") (zeros 1000)) (readAt v id 0L 1004)
    check v
    let v = mount (Disk(disk.Flushed, blockSize))
    check v
    truncate v id (far + 600L)
    truncate v id (far + 1000L)
    sameBytes "far tail after regrowth" (Array.append (Array.sub data 0 600) (zeros 400)) (readAt v id far 2000)
    // The last addressable byte.
    write v id (Int64.MaxValue - 1L) [| 7uy |]
    same "maximum size" Int64.MaxValue (size v id)
    sameBytes "last byte" [| 7uy |] (readAt v id (Int64.MaxValue - 1L) 10)
    refused "write past the maximum" Jfs2.Invalid (tryWrite v id Int64.MaxValue [| 1uy |])
    truncate v id 4L
    sameBytes "truncated to head" (ascii "head") (contents v "sparse")

/// Append until the volume is full; returns the number of bytes stored.
let fill v id =
    let mutable at = 0L
    for step in [ 32768; 512 ] do
        let mutable room = true
        while room do
            match tryWrite v id at (ones step) with
            | Ok n -> at <- at + n
            | Error e ->
                same "exhaustion" Jfs2.Full e
                room <- false
    at

let truncation () =
    let disk = blank 512
    let v = mount disk
    let id = create v "t"
    write v id 0L (ones 1500)
    truncate v id 700L
    truncate v id 1500L
    sameBytes "regrown" (Array.append (ones 700) (zeros 800)) (contents v "t")
    write v id 0L (ones 1500)
    truncate v id 700L
    write v id 900L [| 1uy |]
    sameBytes "write past a shrunken end" (Array.concat [ ones 700; zeros 200; [| 1uy |] ]) (contents v "t")
    truncate v id 0L
    truncate v id 600L
    sameBytes "regrown from empty" (zeros 600) (contents v "t")

    // Reused sectors must not leak what a removed file held, nor may space leak.
    let remove name = ok "remove" (Jfs2.remove v Jfs2.RootId (ascii name) Jfs2.FileKind)
    remove "t"
    let big = create v "big"
    let stored = fill v big
    write v big 100L (pattern 1000 2)
    sameBytes "overwrite on a full volume" (pattern 1000 2) (readAt v big 100L 1000)
    remove "big"
    same "space after removal" stored (fill v (create v "big"))
    remove "big"
    let holed = create v "holed"
    write v holed 700L [| 1uy |]
    truncate v holed 5000L
    sameBytes "partial write" (Array.concat [ zeros 700; [| 1uy |]; zeros 4299 ]) (contents v "holed")
    let short = ok "replace" (Jfs2.replace v Jfs2.RootId (ascii "short") 3L (Jfs2.ofArray (ascii "abc")))
    truncate v short 5000L
    sameBytes "short replacement" (Array.append (ascii "abc") (zeros 4997)) (contents v "short")
    mount (Disk(disk.Flushed, 512)) |> ignore

let corruption () =
    let healthy =
        let disk = blank 512
        let v = mount disk
        write v (create v "victim") 0L (pattern 1500 1)
        write v (create v "other") 0L (pattern 1500 2)
        disk.Flushed
    let find at (wanted: byte[]) =
        seq { pool .. sectors - 1 } |> Seq.find (fun s -> Array.sub healthy (s * 512 + at) wanted.Length = wanted)
    let inode name = find 96 (ascii name)
    let index name = pool - 1 + int (BitConverter.ToInt64(healthy, inode name * 512 + 32))
    let flip sector =
        let image = Array.copy healthy
        image.[sector * 512 + 100] <- image.[sector * 512 + 100] ^^^ 1uy
        Disk(image, 512)
    /// A misdirected write: valid contents at the wrong address.
    let misplace source target =
        let image = Array.copy healthy
        Array.blit healthy (source * 512) image (target * 512) 512
        Disk(image, 512)

    let disk = flip (find 0 (Array.sub (pattern 1500 1) 0 512))
    let v = mount disk
    let id = lookup v "victim"
    // A partial update must not give damaged bytes a new valid checksum.
    refusedUntouched "damaged data" Jfs2.Corrupt disk
        [ fun () -> Jfs2.read v id 0L 1500L (Jfs2.toArray (zeros 1500)) |> Result.map ignore
          fun () -> tryWrite v id 0L (ones 10) |> Result.map ignore
          fun () -> Jfs2.truncate v id 100L ]
    sameBytes "undamaged sectors" (Array.sub (pattern 1500 1) 512 988) (readAt v id 512L 988)
    sameBytes "undamaged file" (pattern 1500 2) (contents v "other")
    write v id 0L (Array.sub (pattern 1500 1) 0 512)
    sameBytes "rewritten sector" (pattern 1500 1) (contents v "victim")

    for what, disk in [ "damaged inode", flip (inode "victim")
                        "damaged index", flip (index "victim")
                        "misplaced inode", misplace (inode "other") (inode "victim")
                        "misplaced index", misplace (index "other") (index "victim") ] do
        let v = ok what (openDisk disk)
        let onVictim action = fun () -> Jfs2.lookup v Jfs2.RootId (ascii "victim") |> Result.bind action |> Result.map ignore
        refusedUntouched what Jfs2.Corrupt disk
            [ onVictim (fun id -> Jfs2.read v id 0L 1500L (Jfs2.toArray (zeros 1500)))
              onVictim (fun id -> tryWrite v id 0L (ones 512))
              fun () ->
                Jfs2.recover disk.Device Jfs2.anyRoom
                |> Result.bind (fun volume -> Jfs2.audit volume.Value true) ]
        sameBytes (what + ": other file") (pattern 1500 2) (contents v "other")

    for what, sector, want in [ "superblock", 0, Jfs2.Corrupt
                                "redo header", 1, Jfs2.Journal
                                "allocation map", mapStart, Jfs2.Corrupt
                                "root directory", pool, Jfs2.Corrupt ] do
        let disk = flip sector
        refusedUntouched what want disk [ fun () -> openDisk disk |> Result.map ignore ]
        refusedUntouched (what + " reformat") Jfs2.Exists disk [ fun () -> Jfs2.format disk.Device ]

let before, after = pattern 1000 3, pattern 3000 4

/// A volume whose file "a" holds `before`, with device counters restarted.
let prepared () =
    let disk = blank 512
    let v = mount disk
    let id = create v "a"
    write v id 0L before
    disk.Arm Int32.MaxValue
    disk, v, id

let holds what expected (image: byte[]) = sameBytes what expected (contents (mount (Disk(image, 512))) "a")

let revocation () =
    let disk, v, id = prepared ()
    let feed = Jfs2.ofArray after
    let revoking = { feed with Jfs2.Get = fun at dst offset count ->
                                            disk.Live <- false
                                            feed.Get at dst offset count }
    refusedUntouched "revoked during a write" revoked disk
        [ fun () -> Jfs2.write v id 0L 3000L revoking |> Result.map ignore ]
    refusedUntouched "revoked" revoked disk
        (everyOperation v id
         @ [ fun () -> openDisk disk |> Result.map ignore
             fun () -> Jfs2.format disk.Device ])
    holds "after revocation" before disk.Latest

// A transaction flushes its redo entries (1), the published header (2), the
// checkpoint (3) and the cleared header (4).
let fences () =
    let disk, v, id = prepared ()
    disk.FailFlush <- 1
    refused "unpublished" ioError (tryWrite v id 0L after)
    sameBytes "unpublished, live" before (contents v "a")
    holds "unpublished, cache kept" before disk.Latest
    holds "unpublished, cache lost" before disk.Flushed
    write v id 0L after
    holds "retried" after disk.Flushed

    for what, arm, cacheLost in
        [ "publication flush", (fun (d: Disk) -> d.FailFlush <- 2), before
          "publication acknowledgement", (fun (d: Disk) -> d.LostAck <- 1L), before
          "checkpoint flush", (fun (d: Disk) -> d.FailFlush <- 3), after
          "log clearing flush", (fun (d: Disk) -> d.FailFlush <- 4), after ] do
        let disk, v, id = prepared ()
        arm disk
        refused what Jfs2.Uncertain (tryWrite v id 0L after)
        // The device works again, but the volume must stay closed to everything.
        disk.LostAck <- -1L
        refusedUntouched (what + ": later use") Jfs2.Uncertain disk (everyOperation v id)
        holds (what + ", cache kept") after disk.Latest
        holds (what + ", cache lost") cacheLost disk.Flushed

    // Only the durable first part of a long write is reported.
    let disk, v, id = prepared ()
    let long = pattern 40000 6
    disk.FailFlush <- 6
    same "durable prefix" 32768L (ok "long write" (tryWrite v id 0L long))
    refusedUntouched "after an uncertain part" Jfs2.Uncertain disk (everyOperation v id)
    holds "long write, cache kept" long disk.Latest
    holds "long write, cache lost" (Array.sub long 0 32768) disk.Flushed

let failingSource () =
    let disk, v, id = prepared ()
    let long = pattern 40000 6
    let feed = Jfs2.ofArray long
    let until limit = { feed with Jfs2.Get = fun at dst offset count ->
                                                refused "reentry" Jfs2.Busy (Jfs2.stat v id)
                                                at < limit && feed.Get at dst offset count }
    refusedUntouched "source failed" Jfs2.Transfer disk
        [ fun () -> Jfs2.write v id 0L 3000L (until 1024L) |> Result.map ignore ]
    sameBytes "source failed" before (contents v "a")
    same "source failed later" 32768L (ok "long write" (Jfs2.write v id 0L 40000L (until 32768L)))
    sameBytes "source failed later" (Array.sub long 0 32768) (contents v "a")
    holds "source failed later, reopened" (Array.sub long 0 32768) disk.Flushed

standard ()
recovery ()
invalid ()
exhausted ()
crash "prefix" (fun disk -> disk.Latest)
crash "last" (fun disk -> disk.FlushedAndNewest)
sparse 512
sparse 4096
truncation ()
corruption ()
revocation ()
fences ()
failingSource ()
printfn "PASS: F# JFS2 scenarios"
