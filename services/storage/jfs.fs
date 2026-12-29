[<AutoOpen>]
module Jfs

// The JFS service: ring protocol, access policy, handles and DMA for one
// partition. The filesystem itself is lib/storage/Jfs2.fs, shared with every
// other client; nothing here knows the disk format.
let jfsTypeFile = Jfs2.FileKind
let jfsTypeDir = Jfs2.DirectoryKind

[<Literal>]
let FS_HANDLE_MODE = 0x40000000

// Private whole-file protocol. Both use the root mount, never a client inode.
// GET [op, mount, nameLen, name...] -> FS_READ reply or [FS_ABSENT].
// PUT [op, mount, nameLen, handle, name...] -> [committed].
let FS_PUT = 15
let FS_GET = 16
let FS_PUT_AT = 17
let FS_ABSENT = 2
let FS_RENAME = 18
let FS_TRUNCATE = 19
let FS_SYNC = 20
// Document frames, root mount only. Each hop reuses this message as its reply:
// [op, mount, handle, length, lane, sender] -> [status, length, handle, ...].
// The client's sender word can only disown a stale request. VFS stamps both
// identity words before forwarding.
let FS_DOCUMENTS = 21
let fsDocumentsBytes = 24
// Lanes are logical client numbers, not VFS slot indices: 0..18 are ordinary
// connections and 19..21 may carry nothing but document frames.
let fsOrdinaryLanes = 19
let fsDelegatedLanes = 3
let fsDocumentLanes = fsOrdinaryLanes + fsDelegatedLanes
// IPC length field, not a limit on files or on disk geometry.
let jfsPutLimit = FS_HANDLE_MODE - 1

// A message carrying a buf owns its reference only once queued. On failure
// both are still the caller's: 0 = no grant, -1 = could not queue.
let fsTrySendBufMsg (ring: int) (msg: int) (h: int) =
    let reader = ringReaderSerial ring
    if reader < 0 || bufGiveTo h reader <> 1 then 0
    elif ringTryWriteWake ring msg = 1 then 1
    else
        bufReclaim h reader
        -1

let fsSendReply (ring: int) (msg: int) =
    if ringTryWriteWake ring msg <> 1 then msgRelease msg

// FS_READ and handle-mode VFS_READ share [status][n][handle]. Consumes h.
let fsSendReadReply (ring: int) (h: int) (n: int) =
    let resp = msgAlloc 12
    if resp = 0 then
        if h <> 0 then bufRelease h
    else
        let mutable sent = 0
        if h <> 0 then
            msgWriteI32 resp 0 1
            msgWriteI32 resp 4 n
            msgWriteI32 resp 8 h
            sent <- fsTrySendBufMsg ring resp h
            if sent <> 1 then bufRelease h
        if sent = 0 then
            msgWriteI32 resp 0 0
            msgWriteI32 resp 4 0
            msgWriteI32 resp 8 0
            fsSendReply ring resp
        elif sent < 0 then msgRelease resp

// As fsTrySendBufMsg, but only to `reader`. If the ring is rebound after the
// check, the grant still names `reader`, so the new process cannot take it.
let fsTrySendBufTo (ring: int) (reader: int) (msg: int) (h: int) =
    if reader <= 0 || ringReaderSerial ring <> reader || bufGiveTo h reader <> 1 then 0
    elif ringTryWriteWake ring msg = 1 then 1
    else
        bufReclaim h reader
        -1

// A reply, or a value <= 0 once `peer` has exited without sending one.
let rec fsAwaitReply (ring: int) (peer: int) : int =
    let r = syncUntil (Recv ring) (deadlineInMs 1000L<ms>)
    if r <> NOT_READY then r
    elif procSerialAlive peer = 1 then fsAwaitReply ring peer
    else trySync (Recv ring) // it may have replied just before exiting

// Fill a held buf from its start and set its length. The caller keeps h.
let fsBufWrite (h: int) (bytes: byte[]) : bool =
    let n = bytes.Length
    if n > bufCap h then false
    else
        let mutable off = 0
        let mutable ok = true
        if n > 0 && bufIsContig h = 1 then
            let dst = bufAtPtr h 0 n
            if kIsNull dst then ok <- false
            else
                Rt.bytesCopyIn bytes dst
                off <- n
        while ok && off < n do
            let span = min (n - off) (bufSpan h off)
            let dst = if span <= 0 then kptrNull else bufAtPtr h off span
            if kIsNull dst then ok <- false
            else
                kCopyArrayBytes dst bytes off span
                off <- off + span
        if ok then bufSetLen h n
        ok

// Copy the first n bytes of a held buf. The caller keeps h.
let fsBufRead (h: int) (n: int) : byte[] option =
    if n < 0 || n > bufLen h then None
    else
        let bytes = Array.zeroCreate<byte> n
        let mutable off = 0
        let mutable ok = true
        while ok && off < n do
            let span = min (n - off) (bufSpan h off)
            let src = if span <= 0 then kptrNull else bufAtPtr h off span
            if kIsNull src then ok <- false
            else
                for i = 0 to span - 1 do bytes.[off + i] <- byte (kRd8 src (i * 1<bytes>))
                off <- off + span
        if ok then Some bytes else None

let private ioResult status : Result<unit, BlockClient.BlockError> =
    if status = 0 then Ok ()
    elif status = BDEV_EBOUNDS then Error BlockClient.OutOfBounds
    elif status = BDEV_EROFS then Error BlockClient.Denied
    elif status = BDEV_EINVAL then Error BlockClient.InvalidArg
    else Error BlockClient.IoError

// The partition in 512-byte sectors. `sector` is 512 bytes of raw memory.
let private jfsDevice (bdh: int) (sectors: int64) (writable: bool) (sector: KPtr) : BlockClient.Device =
    { Capacity = sectors
      BlockSize = Jfs2.SectorBytes
      Writable = writable
      IsLive = fun () -> true
      Read = fun index dst ->
          let status = bdevRead512K64 bdh index sector
          if status = 0 then
              for i = 0 to Jfs2.SectorBytes - 1 do dst.[i] <- byte (kRd8 sector (i * 1<bytes>))
          ioResult status
      Write = fun index src ->
          kCopyArrayBytes sector src 0 Jfs2.SectorBytes
          ioResult (bdevWrite512K64 bdh index sector)
      Flush = fun () -> ioResult (bdevFlush bdh) }

// Whole sectors move by DMA between the partition and a contiguous buf.
let private bufDirect (h: int) (transfer: int64 -> int -> int -> int) : Jfs2.Direct option =
    if bufIsContig h <> 1 then None
    else
        Some { Sectors = fun first count at -> transfer first count (int at) = 0
               Checksum = fun at -> Mem.crc32 (bufAtPtr h (int at) Jfs2.SectorBytes) 512<bytes> }

let private bufSink (bdh: int) (h: int) : Jfs2.Sink =
    { Put = fun at src offset count ->
          let mutable i = 0
          let mutable ok = true
          while ok && i < count do
              let pos = int at + i
              let n = min (count - i) (bufSpan h pos)
              let mem = if n <= 0 then kptrNull else bufAtPtr h pos n
              if kIsNull mem then ok <- false
              else
                  kCopyArrayBytes mem src (offset + i) n
                  i <- i + n
          ok
      Fill = bufDirect h (fun first count at -> bdevRead512N64 bdh first count h at) }

let private bufSource (bdh: int) (h: int) : Jfs2.Source =
    { Get = fun at dst offset count ->
          let mutable i = 0
          let mutable ok = true
          while ok && i < count do
              let pos = int at + i
              let n = min (count - i) (bufSpan h pos)
              let mem = if n <= 0 then kptrNull else bufAtPtr h pos n
              if kIsNull mem then ok <- false
              else
                  for k = 0 to n - 1 do dst.[offset + i + k] <- byte (kRd8 mem (k * 1<bytes>))
                  i <- i + n
          ok
      Drain = bufDirect h (fun first count at -> bdevWrite512N64 bdh first count h at) }

// Bytes carried inline by a request, which outlives the call.
let private inlineSource (mem: KPtr) : Jfs2.Source =
    { Get = fun at dst offset count ->
          if kIsNull mem then false
          else
              for k = 0 to count - 1 do dst.[offset + k] <- byte (kRd8 mem ((int at + k) * 1<bytes>))
              true
      Drain = None }

let private succeeded (r: Result<'T, Jfs2.ErrorCode>) =
    match r with
    | Ok _ -> true
    | Error _ -> false

let private idOrZero (r: Result<int64, Jfs2.ErrorCode>) =
    match r with
    | Ok id -> id
    | Error _ -> 0L

let private nameIs (name: byte[]) (text: string) =
    let mutable same = name.Length = int (strByteLen text)
    let mutable i = 0
    while same && i < name.Length do
        same <- int name.[i] = strByteAt text i
        i <- i + 1
    same

// Only offline provisioning grants document authority. A root PUT never
// touches the tree marker, and may only leave a powerbox token disabled.
// The caller holds the sole reference to h.
let private rootPutAllowed (name: byte[]) (h: int) =
    if nameIs name "powerbox-tree" then false
    elif nameIs name "powerbox" || nameIs name "inner-powerbox" || nameIs name "inner-inner-powerbox" then
        bufLen h = 2 && bufRd8 h 0 = 1 && bufRd8 h 1 = 0
    else true

// Partition length in 512-byte sectors; 0 = unusable.
let private jfsSectors pi =
    if pi < 0 || pi >= partCount then 0L
    else
        let scale = int64 (bdevBlockSize (partDev pi) / 512)
        let blocks = partLen64 pi
        if scale <= 0L || blocks <= 0L || blocks > 0x7FFFFFFFFFFFFFFFL / scale then 0L
        else blocks * scale

// A process heap cannot grow past the window it starts with, and transactions
// and the root audit live there, so the launcher sizes it for the medium. Only
// touched pages cost memory.
let jfsHeap (pi: int) : HeapSize =
    let sectors = jfsSectors pi
    // Audit and allocation maps, then the radix tree of the largest whole-file
    // PUT (see Jfs2.recover), then collector headroom.
    let largestPut = min (int64 jfsPutLimit) (512L * min sectors 0x40000000L)
    // The root also holds a document request, its reply and their decoded copies.
    let documents =
        if sectors > 0L && partKind pi = PART_ROOT_JFS then 4L * int64 MountedDocuments.maxFrame else 0L
    let need = sectors / 4L + largestPut / 20L + 262144L + documents
    // Address space beyond every frame the allocator can hand out is useless.
    // The span it never hands out leaves room below maxPages for the literals
    // the runtime adds; the linker keeps those within the boot window.
    let limit = int64 maxPages * pageSizeL - (pageAllocMinPhys - pageBasePhys)
    heapSize (min limit (max 1048576L (2L * need + 65536L)) * 1L<bytes>)

// Serve partition `pi` from a process started with `jfsHeap pi`. `scratch` is
// one page: it stages each sector and, once its reads are done, a directory reply.
// Reports 1 on fsRespRing once mounted, or 0 as its last use of the arguments.
let jfsProc (tag: string) (pi: int) (fsReqRing: int) (fsRespRing: int) (scratch: KPtr) =
    let rootDisk = pi >= 0 && partKind pi = PART_ROOT_JFS
    let bdh =
        if pi < 0 || (rootDisk && (not rootEnvEnabled || partWritable pi <> 1)) then 0
        else bdevOpen pi

    // Leave the collector room to work. A copying collection of a large live
    // set also needs frames for both copies.
    let room (bytes: int64) =
        bytes + 131072L <= int64 (gcSemispaceBytes ()) && 2L * bytes <= int64 (pageFreeCount ()) * 4096L

    // Environment and workspace media are explicitly provisioned: never format
    // them, and before any COW allocation prove that no reachable object aliases
    // free space or a second owner. Scratch media check metadata lazily.
    let mount () : Jfs2.Volume option =
        let sectors = if bdh = 0 then 0L else jfsSectors pi
        let device = jfsDevice bdh sectors (sectors > 0L && partWritable pi = 1) scratch
        let first = if sectors = 0L then Error Jfs2.Invalid else Jfs2.recover device room
        let recovered =
            match first with
            | Ok None when not rootDisk ->
                match Jfs2.format device with
                | Ok () -> Jfs2.recover device room
                | Error e -> Error e
            | other -> other
        match recovered with
        | Ok (Some volume) ->
            putS "[JFS] mount: journal=1\n"
            let audited =
                if not rootDisk then true
                elif developmentJfs then succeeded (Jfs2.audit volume true)
                else MountedDocuments.auditRoot volume
            if audited && succeeded (Jfs2.activate volume) then
                Some volume
            else None
        | Error Jfs2.Journal ->
            putS "[JFS] mount: journal replay fail\n"
            None
        | _ -> None

    // Low object numbers are already valid IPC handles. For large media use
    // a mount-local translation, never truncate a sector to the wire width.
    let mutable highHandles = kptrNull
    let mutable nextHandle = 0x40000000
    let handle (id: int64) =
        if id <= 0L then 0
        elif id < 0x40000000L then int id
        else
            let mutable p = highHandles
            let mutable h = 0
            while h = 0 && not (kIsNull p) do
                let mutable i = 0
                while h = 0 && i < kRd32 p 12<bytes> do
                    if kRd64 p (16<bytes> + i * 8<bytes>) = id then h <- kRd32 p 8<bytes> + i
                    i <- i + 1
                p <- kRdPtr p 0<bytes>
            if h = 0 && nextHandle < 0x7FFFFFFF then
                if kIsNull highHandles || kRd32 highHandles 12<bytes> = 510 then
                    let q = pageAllocK ()
                    if not (kIsNull q) then
                        kWrPtr q 0<bytes> highHandles
                        kWr32 q 8<bytes> nextHandle
                        kWr32 q 12<bytes> 0
                        highHandles <- q
                if not (kIsNull highHandles) && kRd32 highHandles 12<bytes> < 510 then
                    let i = kRd32 highHandles 12<bytes>
                    kWr64 highHandles (16<bytes> + i * 8<bytes>) id
                    kWr32 highHandles 12<bytes> (i + 1)
                    h <- nextHandle
                    nextHandle <- nextHandle + 1
            h
    let resolve h =
        if h < 0x40000000 then int64 h
        else
            let mutable p = highHandles
            while not (kIsNull p) && h < kRd32 p 8<bytes> do p <- kRdPtr p 0<bytes>
            if kIsNull p || h >= nextHandle then 0L
            else kRd64 p (16<bytes> + (h - kRd32 p 8<bytes>) * 8<bytes>)

    let status ok =
        let r = msgAlloc 4
        if r <> 0 then
            msgWriteI32 r 0 (if ok then 1 else 0)
            fsSendReply fsRespRing r
    let result ok n =
        let r = msgAlloc 8
        if r <> 0 then
            msgWriteI32 r 0 (if ok then 1 else 0)
            msgWriteI32 r 4 (if ok then n else 0)
            fsSendReply fsRespRing r

    // `whole` refuses a file that does not fit instead of shortening it.
    let readFile volume id offset requested whole =
        let size =
            match Jfs2.stat volume id with
            | Ok s when s.Kind = Jfs2.FileKind -> s.Size
            | _ -> -1L
        let refused =
            size < 0L || offset < 0L || requested < 0 || requested > jfsPutLimit || (whole && size > int64 requested)
        let n = if refused || offset >= size then 0 else int (min (int64 requested) (size - offset))
        let h = if refused then 0 else bufAlloc (max 1 n)
        let filled =
            h <> 0 &&
            (match Jfs2.read volume id offset (int64 n) (bufSink bdh h) with
             | Ok got -> got = int64 n
             | Error _ -> false)
        if filled then
            bufSetLen h n
            fsSendReadReply fsRespRing h n
        else
            if h <> 0 then bufRelease h
            fsSendReadReply fsRespRing 0 0

    // Bytes durably written, or -1 for none because of an error.
    let writeFile volume id offset len source =
        match Jfs2.write volume id offset (int64 len) source with
        | Ok n -> int n
        | Error _ -> -1

    // A read replies [1][length][bytes] or [0][0], a change with its status.
    let attributeReply count (bytes: byte[]) =
        let r = msgAlloc (8 + bytes.Length)
        if r > 0 then
            msgWriteI32 r 0 1
            msgWriteI32 r 4 count
            if bytes.Length > 0 then kCopyArrayBytes (msgAtK r 8 bytes.Length) bytes 0 bytes.Length
            fsSendReply fsRespRing r

    let listDir volume id cookie =
        let buf = scratch
        let mutable n = 0
        let mutable next = 0
        let mutable ok = false
        let from = if cookie = 0 then 0L else resolve cookie
        // A nonzero cookie must name an entry, not restart the listing.
        if cookie = 0 || from <> 0L then
            match Jfs2.list volume id from (if cookie = 0 then 13 else 15) with
            | Error _ -> ()
            | Ok listing ->
                ok <- true
                // The listing is complete: no sector is staged here again
                // before the reply is copied out. Clear the last one.
                kZero buf pageBytes
                if cookie = 0 then
                    for i = 0 to 1 do
                        let item = kAdd buf (i * 264<bytes>)
                        kWr32 item 0<bytes> (handle (if i = 0 then id else listing.Parent))
                        kWr16 item 4<bytes> jfsTypeDir
                        kWr16 item 6<bytes> (i + 1)
                        kWr8 item 8<bytes> 46
                        if i = 1 then kWr8 item 9<bytes> 46
                    n <- 2
                for i = 0 to listing.Entries.Count - 1 do
                    let entry = listing.Entries.[i]
                    let item = kAdd buf (n * 264<bytes>)
                    let h = handle entry.Id
                    if h = 0 then ok <- false
                    kWr32 item 0<bytes> h
                    kWr16 item 4<bytes> entry.Info.Kind
                    kWr16 item 6<bytes> entry.Name.Length
                    kCopyArrayBytes (kAdd item 8<bytes>) entry.Name 0 entry.Name.Length
                    n <- n + 1
                next <- handle listing.Next
                if listing.Next <> 0L && next = 0 then ok <- false
        if not ok then
            n <- 0
            next <- 0
        let r = msgAlloc (12 + n * 264)
        if r > 0 then
            msgWriteI32 r 0 (if ok then 1 else 0)
            msgWriteI32 r 4 n
            msgWriteI32 r 8 next
            if n > 0 then kCopy (msgAtK r 12 (n * 264)) buf (n * 264<bytes>)
            fsSendReply fsRespRing r

    // Consumes req. Its buf carries the reply too whenever the reply fits.
    let documentsCall (documents: int -> int -> (unit -> bool) -> byte[] -> byte[]) req =
        let vfs = ringReaderSerial fsRespRing
        let framed = msgSize req = fsDocumentsBytes
        let get off = if framed then msgReadI32 req off else 0
        let h = get 8
        let held = h <> 0 && bufTakeFrom h vfs = 1
        let n = if held then bufLen h else 0
        let lane = get 16
        let sender = get 20
        let alive () = procSerialAlive sender = 1
        let valid =
            held && rootDisk && get 4 = 0 && bufRefs h = 1 &&
            n > 0 && n <= MountedDocuments.maxFrame && get 12 = n &&
            lane >= 0 && lane < fsDocumentLanes && sender > 0 && alive ()
        let request = if valid then fsBufRead h n else None
        let reply =
            match request with
            | Some bytes -> documents lane sender alive bytes
            | None -> Array.zeroCreate<byte> 0
        let length = reply.Length
        let out =
            if length = 0 || length > MountedDocuments.maxFrame then 0
            elif bufCap h >= length then h
            else bufAlloc length
        let filled = out <> 0 && fsBufWrite out reply
        if held && out <> h then bufRelease h
        if filled then
            msgWriteI32 req 0 1
            msgWriteI32 req 4 length
            msgWriteI32 req 8 out
        if not filled || fsTrySendBufTo fsRespRing vfs req out <> 1 then
            if out <> 0 then bufRelease out
            msgWriteI32 req 0 0
            fsSendReply fsRespRing req

    let dispatch volume documents req =
        let size = msgSize req
        let get off = if off + 4 <= size then msgReadI32 req off else 0
        let wide off = if off + 8 <= size then kRd64 (msgPayloadK req) (off * 1<bytes>) else -1L
        let bytesAt off count = Rt.bytesCopyOut (msgAtK req off count) (count * 1<bytes>)
        let op = get 0
        let id = resolve (get 4)
        let n = get 8
        // Empty when absent or malformed, which no operation accepts as a name.
        let nameAt off = if n > 0 && n <= 255 && n <= size - off then bytesAt off n else Array.zeroCreate<byte> 0
        if op = FS_PUT || op = FS_PUT_AT then
            let h = get 12
            let held = h <> 0 && bufTakeGrant h = 1
            let name = nameAt 16
            let allowed = if op = FS_PUT then rootDisk else not rootDisk || developmentJfs
            let dir = if op = FS_PUT then Jfs2.RootId else id
            let ok = held && allowed && name.Length > 0 && size = 16 + n &&
                     bufRefs h = 1 && bufLen h <= jfsPutLimit &&
                     (op <> FS_PUT || rootPutAllowed name h) &&
                     succeeded (Jfs2.replace volume dir name (int64 (bufLen h)) (bufSource bdh h))
            if held then bufRelease h
            msgWriteI32 req 0 (if ok then 1 else 0)
            fsSendReply fsRespRing req
        elif op = FS_DOCUMENTS then documentsCall documents req
        elif op = FS_GET && rootDisk && n > 0 && n <= 255 && size = 12 + n then
            match Jfs2.lookup volume Jfs2.RootId (nameAt 12) with
            | Ok child ->
                readFile volume child 0L jfsPutLimit true
                msgRelease req
            | Error e ->
                let absent =
                    match e with
                    | Jfs2.NotFound -> true
                    | _ -> false
                msgWriteI32 req 0 (if absent then FS_ABSENT else 0)
                fsSendReply fsRespRing req
        else
            if op = FS_SYNC then status (succeeded (Jfs2.sync volume))
            elif rootDisk && not developmentJfs then status false
            elif op = 1 || op = 4 || op = 6 then
                let name = nameAt (if op = 4 then 16 else 12)
                let child =
                    if name.Length = 0 then 0L
                    elif op = 1 then idOrZero (Jfs2.lookup volume id name)
                    else idOrZero (Jfs2.create volume id name (if op = 4 then get 12 else jfsTypeDir))
                let h = handle child
                result (h > 0) h
            elif op = 2 then readFile volume id (wide 8) (if size >= 20 then get 16 else -1) false
            elif op = 3 then
                let flags = get 16
                let len = flags &&& (FS_HANDLE_MODE - 1)
                let written =
                    if flags &&& FS_HANDLE_MODE <> 0 then
                        let h = get 20
                        if h = 0 || bufTake h <> 1 then -1
                        else
                            let w =
                                if flags < 0 || len > bufLen h then -1
                                else writeFile volume id (wide 8) len (bufSource bdh h)
                            bufRelease h
                            w
                    elif flags < 0 || len > size - 20 then -1
                    else writeFile volume id (wide 8) len (inlineSource (msgAtK req 20 len))
                result (written >= 0) written
            elif op = 5 || op = 7 then
                let name = nameAt 12
                status (name.Length > 0 &&
                        succeeded (Jfs2.remove volume id name (if op = 5 then jfsTypeFile else jfsTypeDir)))
            elif op = 8 then listDir volume id n
            elif op = 9 then
                let r = msgAlloc 16
                if r > 0 then
                    match Jfs2.stat volume id with
                    | Ok s ->
                        msgWriteI32 r 0 1
                        msgWriteI32 r 4 s.Kind
                        kWr64 (msgPayloadK r) 8<bytes> s.Size
                    | Error _ ->
                        msgWriteI32 r 0 0
                        msgWriteI32 r 4 0
                        kWr64 (msgPayloadK r) 8<bytes> 0L
                    fsSendReply fsRespRing r
            elif op = FS_RENAME then
                let a = get 12
                let b = get 16
                let replacing = get 20
                status (a > 0 && a <= 255 && b > 0 && b <= 255 && size = 24 + a + b &&
                        (replacing = 0 || replacing = 1) &&
                        succeeded (Jfs2.rename volume id (resolve n) (bytesAt 24 a) (bytesAt (24 + a) b) (replacing = 1)))
            elif op = FS_TRUNCATE then status (succeeded (Jfs2.truncate volume id (wide 8)))
            elif op = 13 then
                match Jfs2.attributes volume id with
                | Ok all -> attributeReply all.Count all.Packed
                | Error _ -> result false 0
            elif op >= 10 && op <= 12 then
                let key = nameAt (if op = 11 then 16 else 12)
                let length = if op = 11 then get 12 else 0
                if key.Length = 0 || length < 0 || length > 255 || (op = 11 && length > size - 16 - n) then result false 0
                elif op = 10 then
                    match Jfs2.getAttribute volume id key with
                    | Ok value -> attributeReply value.Length value
                    | Error _ -> result false 0
                elif op = 11 then status (succeeded (Jfs2.setAttribute volume id key (bytesAt (16 + n) length)))
                else status (succeeded (Jfs2.removeAttribute volume id key))
            else status false
            msgRelease req

    match mount () with
    | None ->
        putS "[JFS] "
        putS tag
        putS " mount FAIL\n"
        if bdh <> 0 then bdevClose bdh
        ringTryWriteWake fsRespRing 0 |> ignore
    | Some volume ->
        // One owner per mount: its state spans every lane and request.
        let documents =
            if rootDisk then MountedDocuments.owner volume
            else fun _ _ _ _ -> Array.zeroCreate<byte> 0
        putS "[JFS] mount OK\n"
        bufCapStrict ()
        ringSetReader fsReqRing
        ringTryWriteWake fsRespRing 1 |> ignore
        while true do
            let req = sync (Recv fsReqRing) 0
            if req > 0 then dispatch volume documents req
