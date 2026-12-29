module CowObjectChecks

// CowFs object transactions, and one mount of CowFs over CowFs over JFS2, as
// compiled by rbtc. Run: scripts/storage/test_cow_objects.sh
// Prints "result 42", or the number of the first failed check. Later checks
// still run after a failure, on whatever objects they have. Every device is
// fresh memory. Crash recovery is covered by test_cow_object_recovery.fsx.

let private blockBytes = 4096
let private gib = 1073741824L
let private root = CowFs.rootId

let private failed = [| 0L |]
let private check (code: int64) (passed: bool) : unit =
    if failed.[0] = 0L && not passed then failed.[0] <- code

// ---- Bytes and names ----

let private same (a: byte[]) (b: byte[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        while i < a.Length && a.[i] = b.[i] do i <- i + 1
        i = a.Length

let private blank (data: byte[]) : bool =
    let mutable i = 0
    while i < data.Length && data.[i] = 0uy do i <- i + 1
    i = data.Length

/// Never zero, so stale data cannot pass for a hole.
let private pattern (seed: int) (count: int) : byte[] =
    Array.init count (fun i -> byte (1 + (i * 31 + i / 256 * 7 + seed) % 255))

/// UTF-16LE. Some ASCII characters stand for other code units, so the test does
/// not depend on how the compiler stores non-ASCII literals:
///   ~ and ^ are e and E with acute; <> is the surrogate pair of U+1F600;
///   {} and {| are U+10428 and U+10400, a cased pair outside the BMP.
let private utf16 (text: string) : byte[] =
    let name = Array.zeroCreate<byte> (2 * text.Length)
    for i = 0 to text.Length - 1 do
        let c = int text.[i]
        let u =
            if c = 126 then 0xE9
            elif c = 94 then 0xC9
            elif c = 60 then 0xD83D
            elif c = 62 then 0xDE00
            elif c = 123 then 0xD801
            elif c = 125 then 0xDC28
            elif c = 124 then 0xDC00
            else c
        name.[2 * i] <- byte (u &&& 255)
        name.[2 * i + 1] <- byte (u >>> 8)
    name

/// The caller's mapping: ASCII letters and e with acute, one code unit at a time.
let private upcase (name: byte[]) : byte[] =
    let folded = Array.copy name
    let mutable i = 0
    while i + 1 < folded.Length do
        let u = int folded.[i] ||| (int folded.[i + 1] <<< 8)
        if (u >= 97 && u <= 122) || u = 0xE9 then folded.[i] <- byte (u - 32)
        i <- i + 2
    folded

// ---- Transactions ----

let private noObject : CowFs.ObjectInfo = { Id = 0L; Directory = false; Links = -1; Length = -1L }
let private noStream : CowFs.StreamInfo = { Name = [||]; Id = 0L; Length = -1L }

/// The value of a step which must succeed, or a stand-in after a failure.
let private need (code: int64) (missing: 'a) (result: Result<'a, VfsScope.ScopeError>) : 'a =
    match result with
    | Ok value -> value
    | Error _ ->
        check code false
        missing

let private pass (code: int64) (result: Result<unit, VfsScope.ScopeError>) : unit = need code () result

let private atomic (code: int64) (missing: 'a) (volume: CowFs.Volume) (write: bool) (body: CowFs.Tx -> 'a) : 'a =
    need code missing (CowFs.atomic volume write (fun tx -> Ok (body tx)))

let private edit (code: int64) (volume: CowFs.Volume) (body: CowFs.Tx -> unit) : unit = atomic code () volume true body
let private view (code: int64) (volume: CowFs.Volume) (body: CowFs.Tx -> unit) : unit = atomic code () volume false body

/// A transaction which fails with exactly this error.
let private refused (want: VfsScope.ScopeError) (volume: CowFs.Volume)
                    (body: CowFs.Tx -> Result<'a, VfsScope.ScopeError>) : bool =
    match CowFs.atomic volume true body with
    | Ok _ -> false
    | Error e -> e = want

/// A transaction which fails; the contract does not say how.
let private rejected (volume: CowFs.Volume) (body: CowFs.Tx -> Result<'a, VfsScope.ScopeError>) : bool =
    match CowFs.atomic volume true body with
    | Ok _ -> false
    | Error _ -> true

let private make (code: int64) (tx: CowFs.Tx) (parent: int64) (name: string) (directory: bool) : int64 =
    let made : CowFs.ObjectInfo = need code noObject (CowFs.createObject tx parent (utf16 name) upcase directory)
    check code (made.Directory = directory && made.Length = 0L)
    made.Id

let private makeFile (code: int64) (tx: CowFs.Tx) (parent: int64) (name: string) (data: byte[]) : int64 =
    let id = make code tx parent name false
    pass code (CowFs.writeStream tx id 0L data)
    id

let private makeStream (code: int64) (tx: CowFs.Tx) (id: int64) (name: string) (data: byte[]) : int64 =
    let made : CowFs.StreamInfo = need code noStream (CowFs.createStream tx id (utf16 name) upcase)
    pass code (CowFs.writeStream tx made.Id 0L data)
    made.Id

/// The object a name leads to, or zero if there is none.
let private find (code: int64) (tx: CowFs.Tx) (parent: int64) (name: string) : int64 =
    match need code None (CowFs.lookupEntry tx parent (utf16 name) upcase) with
    | Some (entry: CowFs.Entry) -> entry.Info.Id
    | None -> 0L

let private info (code: int64) (tx: CowFs.Tx) (id: int64) : CowFs.ObjectInfo = need code noObject (CowFs.info tx id)

/// The directory holds this many entries, one of them spelled exactly so.
let private lists (code: int64) (tx: CowFs.Tx) (parent: int64) (count: int) (name: string) : bool =
    let entries : CowFs.Entry[] = need code [||] (CowFs.entries tx parent)
    let wanted = utf16 name
    let mutable found = 0
    for i = 0 to entries.Length - 1 do
        if same entries.[i].Name wanted then found <- found + 1
    entries.Length = count && found = 1

/// The stream holds exactly this.
let private holds (code: int64) (tx: CowFs.Tx) (stream: int64) (data: byte[]) : bool =
    let found : CowFs.StreamInfo = need code noStream (CowFs.streamInfo tx stream)
    found.Id = stream && found.Length = int64 data.Length &&
    same data (need code [||] (CowFs.readStream tx stream 0L data.Length))

let private hasMeta (code: int64) (tx: CowFs.Tx) (id: int64) (tag: int) (data: byte[]) : bool =
    match need code None (CowFs.getMeta tx id tag) with
    | Some found -> same data found
    | None -> false

let private lacksMeta (code: int64) (tx: CowFs.Tx) (id: int64) (tag: int) : bool =
    match CowFs.getMeta tx id tag with
    | Ok None -> true
    | _ -> false

/// Neither the object nor its default stream exists any more.
let private objectGone (volume: CowFs.Volume) (id: int64) : bool =
    refused VfsScope.NotFound volume (fun tx -> CowFs.info tx id) &&
    refused VfsScope.NotFound volume (fun tx -> CowFs.streamInfo tx id)

let private streamGone (volume: CowFs.Volume) (stream: int64) : bool =
    refused VfsScope.NotFound volume (fun tx -> CowFs.streamInfo tx stream)

// ---- Devices ----

let private newBlocks (count: int) : byte[][] = Array.init count (fun _ -> Array.zeroCreate<byte> blockBytes)

let private memoryDevice (blocks: byte[][]) : BlockClient.Device =
    let refusal (index: int64) (data: byte[]) : BlockClient.BlockError option =
        if index < 0L || index >= int64 blocks.Length then Some BlockClient.OutOfBounds
        elif data.Length <> blockBytes then Some BlockClient.InvalidArg
        else None
    { Capacity = int64 blocks.Length
      BlockSize = blockBytes
      Writable = true
      IsLive = fun () -> true
      Read = fun index data ->
        match refusal index data with
        | Some e -> Error e
        | None ->
            Array.blit blocks.[int index] 0 data 0 blockBytes
            Ok ()
      Write = fun index data ->
        match refusal index data with
        | Some e -> Error e
        | None ->
            Array.blit data 0 blocks.[int index] 0 blockBytes
            Ok ()
      Flush = fun () -> Ok () }

let private onFresh (code: int64) (test: CowFs.Volume -> unit) : unit =
    match CowFs.format (memoryDevice (newBlocks 512)) with
    | VfsScope.Err _ -> check code false
    | VfsScope.Ok volume ->
        test volume
        CowFs.close volume

// ---- Creation and names ----

let private checkCreate (volume: CowFs.Volume) : unit =
    let data = pattern 1 6000
    let label = pattern 2 5000
    let meta = pattern 3 10000
    let id =
        atomic 101L 0L volume true (fun tx ->
            let id = makeFile 102L tx root "Caf~<>.txt" data
            pass 103L (CowFs.setMeta tx id 7 (Some meta))
            makeStream 104L tx id "Lab~l<>" label |> ignore
            id)
    view 105L volume (fun tx ->
        check 106L (id <> 0L && find 106L tx root "cAF^<>.TXT" = id)
        check 107L (lists 107L tx root 1 "Caf~<>.txt")
        let file = info 108L tx id
        check 109L (file.Id = id && not file.Directory && file.Links = 1 && file.Length = 6000L)
        check 110L (holds 110L tx id data)
        check 111L (hasMeta 111L tx id 7 meta && lacksMeta 111L tx id 8)
        let streams : CowFs.StreamInfo[] = need 112L [||] (CowFs.streams tx id)
        check 113L (streams.Length = 2)
        if streams.Length = 2 then
            let first = if streams.[0].Id = id then 0 else 1
            check 114L (streams.[first].Id = id && streams.[first].Name.Length = 0 && streams.[first].Length = 6000L)
            let named = streams.[1 - first]
            check 115L (named.Id <> id && same named.Name (utf16 "Lab~l<>"))
            check 116L (holds 116L tx named.Id label))
    check 117L (refused VfsScope.AlreadyExists volume (fun tx -> CowFs.createStream tx id (utf16 "LAB^L<>") upcase))
    edit 118L volume (fun tx -> pass 119L (CowFs.setMeta tx id 7 None))
    view 120L volume (fun tx -> check 121L (lacksMeta 121L tx id 7 && holds 121L tx id data))

let private checkNames (volume: CowFs.Volume) : unit =
    let data = pattern 4 300
    let id = atomic 131L 0L volume true (fun tx -> makeFile 132L tx root "r~sum~" data)
    // Only the supplied mapping decides what collides: it leaves this pair alone.
    edit 133L volume (fun tx ->
        let small = make 134L tx root "{}" false
        let capital = make 135L tx root "{|" false
        check 136L (small <> capital && find 136L tx root "{}" = small && find 136L tx root "{|" = capital))

    // A collision also discards what its transaction did before.
    check 137L (refused VfsScope.AlreadyExists volume (fun tx ->
        makeFile 138L tx root "early" data |> ignore
        CowFs.createObject tx root (utf16 "R^SUM^") upcase false))
    check 139L (refused VfsScope.AlreadyExists volume (fun tx ->
        CowFs.moveEntry tx root (utf16 "{}") root (utf16 "R^sum~") upcase false))
    view 140L volume (fun tx ->
        check 141L (find 141L tx root "early" = 0L && find 141L tx root "{}" <> 0L)
        check 142L (lists 142L tx root 3 "r~sum~" && holds 142L tx id data))

    edit 143L volume (fun tx ->
        pass 144L (CowFs.moveEntry tx root (utf16 "r~sum~") root (utf16 "R^sum~") upcase false))
    view 145L volume (fun tx ->
        check 146L (lists 146L tx root 3 "R^sum~" && find 146L tx root "r~sum~" = id)
        check 147L ((info 147L tx id).Links = 1 && holds 147L tx id data))

// ---- Links and live handles ----

let private checkLinks (volume: CowFs.Volume) : unit =
    let data = pattern 5 5000
    let changed = pattern 6 5000
    let meta = pattern 7 40
    let dir = atomic 201L 0L volume true (fun tx -> make 202L tx root "dir" true)
    let id = atomic 203L 0L volume true (fun tx -> makeFile 204L tx root "one" data)
    edit 205L volume (fun tx -> pass 206L (CowFs.linkObject tx id dir (utf16 "two") upcase false))
    view 207L volume (fun tx ->
        check 208L (find 208L tx root "one" = id && find 208L tx dir "two" = id)
        check 209L ((info 209L tx id).Links = 2))
    check 210L (refused VfsScope.AlreadyExists volume (fun tx ->
        CowFs.linkObject tx id dir (utf16 "TWO") upcase false))

    // One object: a change made through either name is seen through both.
    edit 211L volume (fun tx ->
        pass 212L (CowFs.writeStream tx (find 212L tx dir "two") 0L changed)
        pass 213L (CowFs.setMeta tx (find 213L tx root "one") 1 (Some meta)))
    edit 214L volume (fun tx -> pass 215L (CowFs.unlinkEntry tx root (utf16 "ONE") upcase))
    view 216L volume (fun tx ->
        check 217L (find 217L tx root "one" = 0L && find 217L tx dir "two" = id)
        check 218L ((info 218L tx id).Links = 1)
        check 219L (holds 219L tx id changed && hasMeta 219L tx id 1 meta))
    edit 220L volume (fun tx -> pass 221L (CowFs.unlinkEntry tx dir (utf16 "two") upcase))
    check 222L (objectGone volume id)

// Capacity and free blocks, in the order of BlockTree.space.
let private freeBlocks (code: int64) (volume: CowFs.Volume) : int64 =
    let (total, free) = need code (0L, 0L) (CowFs.space volume)
    check code (free > 0L && free < total)
    free

let private checkLiveFile (volume: CowFs.Volume) : unit =
    let data = pattern 8 160000
    let edge = pattern 9 100
    let other = pattern 10 70
    let id = atomic 231L 0L volume true (fun tx -> makeFile 232L tx root "live" data)
    CowFs.retain volume id
    edit 233L volume (fun tx -> pass 234L (CowFs.unlinkEntry tx root (utf16 "live") upcase))
    let next = atomic 235L 0L volume true (fun tx -> makeFile 236L tx root "live" other)
    check 237L (next <> id)
    view 238L volume (fun tx ->
        check 239L (find 239L tx root "live" = next)
        check 240L ((info 240L tx id).Links = 0 && holds 240L tx id data))
    // The handle still writes, and its writes stay out of the new file.
    edit 241L volume (fun tx -> pass 242L (CowFs.writeStream tx id 0L edge))
    view 243L volume (fun tx ->
        check 244L (same edge (need 244L [||] (CowFs.readStream tx id 0L 100)))
        check 245L (holds 245L tx next other))
    let held = freeBlocks 246L volume
    pass 247L (CowFs.release volume id)
    check 248L (objectGone volume id)
    // The data alone filled 39 blocks.
    check 249L (freeBlocks 249L volume >= held + 32L)
    view 250L volume (fun tx -> check 251L (find 251L tx root "live" = next && holds 251L tx next other))

/// A stream is retained by its own id, apart from its file.
let private checkLiveStream (volume: CowFs.Volume) : unit =
    let data = pattern 11 3000
    let before = pattern 12 5000
    let after = pattern 13 60
    let id = atomic 261L 0L volume true (fun tx -> makeFile 262L tx root "file" data)
    let old = atomic 263L 0L volume true (fun tx -> makeStream 264L tx id "tag" before)
    CowFs.retain volume old
    edit 265L volume (fun tx -> pass 266L (CowFs.unlinkStream tx id (utf16 "TAG") upcase))
    let fresh = atomic 267L 0L volume true (fun tx -> makeStream 268L tx id "tag" after)
    check 269L (fresh <> old)
    view 270L volume (fun tx ->
        check 271L (holds 271L tx old before && holds 271L tx fresh after)
        let streams : CowFs.StreamInfo[] = need 272L [||] (CowFs.streams tx id)
        check 273L (streams.Length = 2 && streams.[0].Id <> old && streams.[1].Id <> old))
    pass 274L (CowFs.release volume old)
    check 275L (streamGone volume old)
    view 276L volume (fun tx -> check 277L (holds 277L tx fresh after && holds 277L tx id data))

let private checkReplace (volume: CowFs.Volume) : unit =
    let winner = pattern 14 5000
    let loser = pattern 15 7000
    let meta = pattern 16 2000
    let a = atomic 281L 0L volume true (fun tx -> make 282L tx root "a" true)
    let b = atomic 283L 0L volume true (fun tx -> make 284L tx root "b" true)
    let source = atomic 285L 0L volume true (fun tx -> makeFile 286L tx a "source" winner)
    let victim =
        atomic 287L 0L volume true (fun tx ->
            let id = makeFile 288L tx b "target" loser
            pass 289L (CowFs.setMeta tx id 1 (Some meta))
            id)
    CowFs.retain volume victim
    check 290L (refused VfsScope.AlreadyExists volume (fun tx ->
        CowFs.moveEntry tx a (utf16 "source") b (utf16 "TARGET") upcase false))
    edit 291L volume (fun tx ->
        pass 292L (CowFs.moveEntry tx a (utf16 "source") b (utf16 "TARGET") upcase true))
    view 293L volume (fun tx ->
        check 294L (find 294L tx a "source" = 0L && lists 294L tx b 1 "TARGET")
        check 295L (find 295L tx b "target" = source && (info 295L tx source).Links = 1 && holds 295L tx source winner)
        check 296L ((info 296L tx victim).Links = 0 && holds 296L tx victim loser && hasMeta 296L tx victim 1 meta))
    pass 297L (CowFs.release volume victim)
    check 298L (objectGone volume victim)
    view 299L volume (fun tx -> check 300L (holds 300L tx source winner))

// ---- Sparse data and directory trees ----

let private checkSparse (volume: CowFs.Volume) : unit =
    let head = pattern 17 6000
    let tail = pattern 18 5000
    let offset = 4L * gib + 3996L
    let finish = offset + 5000L
    let id =
        atomic 311L 0L volume true (fun tx ->
            let id = makeFile 312L tx root "sparse" head
            pass 313L (CowFs.writeStream tx id offset tail)
            id)
    let read code tx at count = need code [||] (CowFs.readStream tx id at count)
    view 314L volume (fun tx ->
        check 315L ((info 315L tx id).Length = finish)
        check 316L (same head (read 316L tx 0L 6000))
        // The offset modulo 4 GiB must not alias the start of the file.
        let gap = read 317L tx (offset - 5000L) 5000
        check 317L (gap.Length = 5000 && blank gap)
        check 318L (same tail (read 318L tx offset 5000)))
    // Shrink within the first block, then grow over both old ranges.
    edit 319L volume (fun tx -> pass 320L (CowFs.resizeStream tx id 100L))
    view 321L volume (fun tx -> check 322L (holds 322L tx id (Array.sub head 0 100)))
    edit 323L volume (fun tx -> pass 324L (CowFs.resizeStream tx id finish))
    view 325L volume (fun tx ->
        check 326L ((info 326L tx id).Length = finish)
        check 327L (same (Array.sub head 0 100) (read 327L tx 0L 100))
        let near = read 328L tx 100L 5900
        check 328L (near.Length = 5900 && blank near)
        let far = read 329L tx offset 5000
        check 329L (far.Length = 5000 && blank far))

let private checkCycles (volume: CowFs.Volume) : unit =
    let outer = atomic 341L 0L volume true (fun tx -> make 342L tx root "outer" true)
    let middle = atomic 343L 0L volume true (fun tx -> make 344L tx outer "middle" true)
    let inner = atomic 345L 0L volume true (fun tx -> make 346L tx middle "inner" true)
    let moveOuter target tx = CowFs.moveEntry tx root (utf16 "outer") target (utf16 "loop") upcase false
    check 347L (rejected volume (moveOuter outer))
    check 348L (rejected volume (moveOuter inner))
    let parentOf code tx id = need code 0L (CowFs.parent tx id)
    view 349L volume (fun tx ->
        check 350L (find 350L tx root "outer" = outer && find 350L tx outer "loop" = 0L && find 350L tx inner "loop" = 0L)
        check 351L (parentOf 351L tx root = root && parentOf 351L tx outer = root)
        check 352L (parentOf 352L tx middle = outer && parentOf 352L tx inner = middle))
    // Moving a directory up is not a cycle, and what it holds comes along.
    edit 353L volume (fun tx ->
        pass 354L (CowFs.moveEntry tx outer (utf16 "middle") root (utf16 "middle") upcase false))
    view 355L volume (fun tx ->
        check 356L (parentOf 356L tx middle = root && parentOf 356L tx inner = middle)
        check 357L (find 357L tx outer "middle" = 0L && find 357L tx middle "inner" = inner))

// ---- One transaction of many edits: aborted, committed, remounted ----

let private checkCompound () : unit =
    let oldData = pattern 21 6000
    let oldLabel = pattern 22 5000
    let oldMeta = pattern 23 3000
    let victimData = pattern 24 4500
    let doomedData = pattern 25 4200
    let newData = pattern 26 9000
    let newLabel = pattern 27 200
    let newMeta = pattern 28 12000

    let blocks = newBlocks 512
    match CowFs.format (memoryDevice blocks) with
    | VfsScope.Err _ -> check 401L false
    | VfsScope.Ok volume ->
        let dir = atomic 402L 0L volume true (fun tx -> make 403L tx root "dir" true)
        let old = atomic 404L 0L volume true (fun tx -> makeFile 405L tx root "old" oldData)
        let label =
            atomic 406L 0L volume true (fun tx ->
                pass 407L (CowFs.setMeta tx old 1 (Some oldMeta))
                makeStream 408L tx old "label" oldLabel)
        let victim = atomic 409L 0L volume true (fun tx -> makeFile 410L tx root "victim" victimData)
        let doomed = atomic 411L 0L volume true (fun tx -> makeFile 412L tx root "doomed" doomedData)

        /// Returns the id of the created file.
        let change (tx: CowFs.Tx) : int64 =
            let made = makeFile 413L tx root "new" newData
            pass 414L (CowFs.setMeta tx made 1 (Some newMeta))
            makeStream 415L tx made "label" newLabel |> ignore
            pass 416L (CowFs.linkObject tx made dir (utf16 "alias") upcase false)
            pass 417L (CowFs.setMeta tx old 1 None)
            pass 418L (CowFs.unlinkStream tx old (utf16 "label") upcase)
            pass 419L (CowFs.resizeStream tx old 100L)
            pass 420L (CowFs.moveEntry tx root (utf16 "old") root (utf16 "victim") upcase true)
            pass 421L (CowFs.unlinkEntry tx root (utf16 "doomed") upcase)
            // The transaction sees its own edits.
            check 422L (find 422L tx dir "alias" = made && find 422L tx root "victim" = old)
            check 423L (holds 423L tx made newData && holds 423L tx old (Array.sub oldData 0 100))
            made

        // Every edit succeeds, and then the caller gives up. No other step
        // reports this error, so it must be the caller's own.
        check 424L (refused VfsScope.EntryLimitExceeded volume (fun tx ->
            change tx |> ignore
            (Error VfsScope.EntryLimitExceeded : Result<unit, VfsScope.ScopeError>)))
        view 425L volume (fun tx ->
            check 426L (lists 426L tx root 4 "old" && find 426L tx root "new" = 0L && find 426L tx dir "alias" = 0L)
            check 427L (find 427L tx root "old" = old && find 427L tx root "victim" = victim && find 427L tx root "doomed" = doomed)
            check 428L (holds 428L tx old oldData && holds 428L tx label oldLabel && hasMeta 428L tx old 1 oldMeta)
            check 429L (holds 429L tx victim victimData && holds 429L tx doomed doomedData))

        CowFs.retain volume doomed
        let made = atomic 430L 0L volume true change
        let checkChanged (code: int64) (volume: CowFs.Volume) : unit =
            view code volume (fun tx ->
                check (code + 1L) (lists code tx root 3 "victim" && lists code tx dir 1 "alias")
                check (code + 2L) (find code tx root "new" = made && find code tx dir "alias" = made && (info code tx made).Links = 2)
                check (code + 3L) (holds code tx made newData && hasMeta code tx made 1 newMeta)
                let streams : CowFs.StreamInfo[] = need code [||] (CowFs.streams tx made)
                check (code + 4L) (streams.Length = 2)
                for i = 0 to streams.Length - 1 do
                    if streams.[i].Id <> made then
                        check (code + 5L) (same streams.[i].Name (utf16 "label") && holds code tx streams.[i].Id newLabel)
                check (code + 6L) (find code tx root "victim" = old && holds code tx old (Array.sub oldData 0 100))
                check (code + 7L) (lacksMeta code tx old 1 && find code tx root "doomed" = 0L))
            check (code + 8L) (objectGone volume victim && streamGone volume label)
        checkChanged 440L volume
        view 431L volume (fun tx -> check 432L (holds 432L tx doomed doomedData))
        pass 433L (CowFs.release volume doomed)
        check 434L (objectGone volume doomed)
        pass 435L (CowFs.flush volume)
        CowFs.close volume
        check 436L (rejected volume (fun tx -> CowFs.info tx root))

        // Nothing but the blocks survives.
        match CowFs.openVolume (memoryDevice blocks) with
        | VfsScope.Err _ -> check 437L false
        | VfsScope.Ok again ->
            checkChanged 450L again
            check 438L (objectGone again doomed)
            CowFs.close again

// ---- CowFs, CowFs and JFS2 in one namespace ----

let private grantAll (provider: VfsScope.Provider) : VfsScope.Grant option =
    match VfsScope.issueRootGrant provider 1L "" VfsScope.ReadWrite gib 100 with
    | VfsScope.Ok grant -> Some grant
    | VfsScope.Err _ -> None

let private graft (outer: VfsScope.Grant option) (path: string) (inner: VfsScope.Grant option) : VfsScope.Grant option =
    match outer, inner with
    | Some a, Some b ->
        match VfsMount.mount a path b with
        | VfsScope.Ok provider -> grantAll provider
        | VfsScope.Err _ -> None
    | _ -> None

let private scoped (code: int64) (result: VfsScope.ScopeResult<'a>) : unit =
    match result with
    | VfsScope.Ok _ -> ()
    | VfsScope.Err _ -> check code false

let private reads (grant: VfsScope.Grant option) (path: string) (data: byte[]) : bool =
    match grant with
    | None -> false
    | Some g ->
        match VfsScope.read g path with
        | VfsScope.Ok found -> same data found
        | VfsScope.Err _ -> false

let private checkMounts () : unit =
    let first = pattern 31 5000
    let second = pattern 32 6000
    let third = pattern 33 700
    let part = pattern 34 1000
    // A hole, then data which starts and ends inside JFS2 sectors.
    let ranged = Array.append (Array.zeroCreate<byte> 700) part

    let compose (a: CowFs.Volume) (b: CowFs.Volume) (c: Jfs2.Volume) : VfsScope.Grant option =
        graft (grantAll (CowFs.provider a)) "mnt" (graft (grantAll (CowFs.provider b)) "jfs" (grantAll (Jfs2.provider c)))

    /// The same name leads to a different file system at each level.
    let checkFiles (code: int64) (whole: VfsScope.Grant option) (a: CowFs.Volume) (b: CowFs.Volume) (c: Jfs2.Volume) : unit =
        check code (reads whole "own" first && reads whole "mnt/own" second && reads whole "mnt/jfs/own" third)
        check (code + 1L) (reads whole "mnt/jfs/dir/range" ranged)
        check (code + 2L) (reads (grantAll (CowFs.provider a)) "own" first)
        check (code + 3L) (reads (grantAll (CowFs.provider b)) "own" second)
        check (code + 4L) (reads (grantAll (Jfs2.provider c)) "own" third)
        check (code + 5L) (reads (grantAll (Jfs2.provider c)) "dir/range" ranged)

    let fill (g: VfsScope.Grant) : unit =
        scoped 510L (VfsScope.write g "own" first)
        scoped 511L (VfsScope.write g "mnt/own" second)
        scoped 512L (VfsScope.write g "mnt/jfs/own" third)
        scoped 513L (VfsScope.mkdir g "mnt/jfs/dir")
        scoped 514L (VfsScope.write g "mnt/jfs/dir/range" [||])
        match VfsScope.writeRange g "mnt/jfs/dir/range" 700L part with
        | VfsScope.Ok n -> check 515L (n = 1000)
        | VfsScope.Err _ -> check 515L false
        match VfsScope.rename g "own" "mnt/jfs/moved" with
        | VfsScope.Err e -> check 516L (e = VfsScope.Denied)
        | VfsScope.Ok _ -> check 516L false
        scoped 517L (VfsScope.flush g)

    // Two CowFs slices of one disk, with unowned blocks between and after them.
    let blocks = newBlocks 600
    let disk = memoryDevice blocks
    match BlockGeom.slice disk 0L 250L, BlockGeom.slice disk 300L 250L, SparseRam.create 4096L 512 with
    | Ok left, Ok right, Some (jfsDevice, wipe) ->
        match CowFs.format left, CowFs.format right, Jfs2.format jfsDevice with
        | VfsScope.Ok a, VfsScope.Ok b, Ok () ->
            match Jfs2.openVolume jfsDevice Jfs2.anyRoom with
            | Error _ -> check 503L false
            | Ok c ->
                scoped 504L (CowFs.mkdir a [| "mnt" |])
                scoped 505L (CowFs.mkdir b [| "jfs" |])
                let whole = compose a b c
                match whole with
                | None -> check 506L false
                | Some g ->
                    fill g
                    checkFiles 520L whole a b c
                    CowFs.close b
                    check 526L (not (VfsScope.isLive g))
                CowFs.close b
                CowFs.close a
                Jfs2.close c
            match CowFs.openVolume left, CowFs.openVolume right, Jfs2.openVolume jfsDevice Jfs2.anyRoom with
            | VfsScope.Ok a, VfsScope.Ok b, Ok c ->
                checkFiles 530L (compose a b c) a b c
                CowFs.close a
                CowFs.close b
                Jfs2.close c
            | _ -> check 507L false
        | _ -> check 502L false
        wipe ()
        let mutable clean = true
        for i = 0 to blocks.Length - 1 do
            if (i >= 250 && i < 300) || i >= 550 then clean <- clean && blank blocks.[i]
        check 540L clean
    | _ -> check 501L false

let main () : int64 =
    onFresh 100L checkCreate
    onFresh 130L checkNames
    onFresh 200L checkLinks
    onFresh 230L checkLiveFile
    onFresh 260L checkLiveStream
    onFresh 280L checkReplace
    onFresh 310L checkSparse
    onFresh 340L checkCycles
    checkCompound ()
    checkMounts ()
    if failed.[0] = 0L then 42L else failed.[0]
